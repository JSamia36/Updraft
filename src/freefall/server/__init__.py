"""WebSocket sessions and an owner-only local control channel.

POSIX uses a unix socket in ~/.freefall (0700). Windows has no asyncio unix
server, so there the control channel is a loopback TCP port; its port and a
random per-run token go to ~/.freefall/control-<port>.json, protected by the
user profile's ACLs, and every request must carry that token.
"""

import asyncio
import hmac
import http
import ipaddress
import json
import logging
import os
import secrets
import struct
import sys
import tempfile
from pathlib import Path

from starlette.applications import Starlette
from starlette.requests import Request as StarletteRequest
from starlette.responses import Response as StarletteResponse
from starlette.routing import Route
from websockets.asyncio.server import ServerConnection, serve as listen
from websockets.exceptions import ConnectionClosed, InvalidMessage, InvalidUpgrade

from ..audio import local_neural_tts
from ..audio.neural_tts import (
    DEFAULT_NEURAL_VOICE,
    DEFAULT_TTS_ENGINE,
    NeuralTtsService,
    NeuralTtsUnavailable,
    default_service as default_tts_service,
    list_voices as list_neural_voices,
    prefetch_neural_tts,
)
from .dispatch import DryRunOnly
from .session import Session


def socket_path(port):
    directory = Path.home() / ".freefall"
    if sys.platform == "win32":
        directory.mkdir(parents=True, exist_ok=True)
        return directory / f"control-{port}.json"
    directory.mkdir(mode=0o700, exist_ok=True)
    info = directory.stat()
    if info.st_uid == os.getuid() and info.st_mode & 0o077 and not info.st_mode & 0o022:
        # Made earlier under the default umask: others could read it but never
        # write to it, so nothing can have been planted and tightening is safe.
        directory.chmod(0o700)
        info = directory.stat()
    if info.st_uid != os.getuid() or info.st_mode & 0o077:
        raise PermissionError("~/.freefall must be private (0700)")
    return directory / f"control-{port}.sock"


class Hub:
    def __init__(self, cfg):
        self.cfg = cfg
        self.sessions = set()

    async def websocket(self, ws):
        if ws.request.path != "/v1/session":
            await ws.close(1008, "expected /v1/session")
            return
        s = Session(self.cfg, ws)
        try:
            raw = await asyncio.wait_for(ws.recv(), 10)
            if not isinstance(raw, str):
                raise ValueError
            first = json.loads(raw)
            if not isinstance(first["data"], dict):
                raise ValueError
            if first["type"] != "session.create":
                raise ValueError
            await s.create(first["data"])
            self.sessions.add(s)
            async for msg in ws:
                try:
                    await s.receive(msg)
                except DryRunOnly as exc:
                    await s.emit("error", code="dry_run_only", message=str(exc))
                except (
                    ValueError,
                    TypeError,
                    KeyError,
                    AttributeError,
                    RecursionError,
                    OverflowError,
                    SyntaxError,
                    struct.error,
                    OSError,
                ):
                    await s.emit(
                        "error",
                        code="bad_event",
                        message="Invalid event or busy session",
                    )
        except (ValueError, TypeError, KeyError, IndexError, RecursionError, TimeoutError):
            await ws.close(1008, "invalid session.create or missing consent")
        except ConnectionClosed:
            pass
        finally:
            self.sessions.discard(s)
            await s.close()

    async def control(self, reader, writer, *, token=None):
        try:
            req = json.loads(await asyncio.wait_for(reader.readline(), 5))
            if token is not None:  # Windows loopback port: anyone local can connect
                presented = req.pop("token", None) if isinstance(req, dict) else None
                if not isinstance(presented, str) or not hmac.compare_digest(presented, token):
                    raise ValueError("unauthorized")
            if not self.sessions:
                result = {"offline": True}
            elif len(self.sessions) > 1:
                raise ValueError("connect only one app for MCP control")
            else:
                result = {"value": await next(iter(self.sessions)).call(**req)}
        except ValueError as exc:
            result = {"error": str(exc)}
        except Exception:
            result = {"error": "control request failed"}
        try:
            writer.write(json.dumps(result).encode() + b"\n")
            await writer.drain()
        finally:
            writer.close()


def active_port_path() -> Path:
    directory = Path.home() / ".freefall"
    directory.mkdir(parents=True, exist_ok=True)
    return directory / "active-port.txt"


def discover_port(default: int = 8765) -> int:
    """Port of the running brain on Windows (active-port.txt), else `default`."""
    env = os.environ.get("FREEFALL_PORT")
    if env:
        try:
            return int(env)
        except ValueError:
            pass
    if sys.platform == "win32":
        try:
            p = active_port_path()
            if p.is_file():
                port = int(p.read_text(encoding="utf-8").strip())
                if 1 <= port <= 65535 and socket_path(port).is_file():
                    return port
        except (OSError, ValueError):
            pass
    return default


class _WindowsControl:
    """Loopback control server plus its endpoint file, removed on exit."""

    def __init__(self, server, path, ws_port: int | None = None):
        self.server = server
        self.path = path
        self.ws_port = ws_port
        self._port_file: Path | None = None
        if ws_port and ws_port > 0:
            try:
                pf = active_port_path()
                pf.write_text(str(ws_port), encoding="utf-8")
                self._port_file = pf
            except OSError:
                self._port_file = None

    async def __aenter__(self):
        return self

    async def __aexit__(self, *exc):
        self.path.unlink(missing_ok=True)
        if self._port_file is not None:
            try:
                if self._port_file.is_file() and self._port_file.read_text(encoding="utf-8").strip() == str(self.ws_port):
                    self._port_file.unlink(missing_ok=True)
            except OSError:
                pass
        self.server.close()
        await self.server.wait_closed()
        return False


async def _start_windows_control(hub, path, ws_port: int | None = None):
    token = secrets.token_hex(32)
    server = await asyncio.start_server(
        lambda r, w: hub.control(r, w, token=token), "127.0.0.1", 0, limit=256 << 10
    )
    path = Path(path)
    tmp = None
    try:
        fd, name = tempfile.mkstemp(dir=str(path.parent), prefix=path.name + ".", suffix=".tmp")
        tmp = Path(name)
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            fh.write(json.dumps({"port": server.sockets[0].getsockname()[1], "token": token}))
        os.replace(tmp, path)
    except BaseException:
        if tmp is not None:
            tmp.unlink(missing_ok=True)
        server.close()
        await server.wait_closed()
        raise
    return _WindowsControl(server, path, ws_port=ws_port)


class _ProbeFilter(logging.Filter):
    """Drop websockets' "opening handshake failed" traceback when the peer was
    only checking the port: the macOS app connects and closes to see whether a
    brain is listening, and plain HTTP clients send `Connection: close`. Any
    other handshake failure keeps its traceback."""

    def filter(self, record: logging.LogRecord) -> bool:
        if record.getMessage() != "opening handshake failed" or not record.exc_info:
            return True
        exc = record.exc_info[1]
        probe = isinstance(exc, InvalidUpgrade) or (
            isinstance(exc, InvalidMessage) and isinstance(exc.__cause__, EOFError)
        )
        return not probe


def ws_logger() -> logging.Logger:
    log = logging.getLogger("freefall.server.ws")
    if not any(isinstance(f, _ProbeFilter) for f in log.filters):
        log.addFilter(_ProbeFilter())
    return log


_MAX_HTTP_BODY_BYTES = 64 * 1024
_MAX_HTTP_HEADER_BYTES = 16 * 1024
_TTS_HTTP_PREFIXES = (b"POST /v1/tts ", b"POST /v1/tts?", b"GET /v1/tts/voices ", b"GET /v1/tts/voices?")


def _is_loopback_host(host: str | None) -> bool:
    if not host or not isinstance(host, str):
        return False
    h = host.strip().lower().strip("[]")
    if h in {"127.0.0.1", "::1", "::ffff:127.0.0.1", "localhost", "testclient"}:
        return True
    if h.startswith("::ffff:"):
        h = h[7:]
    try:
        return ipaddress.ip_address(h).is_loopback
    except ValueError:
        return False


def _json_response_tuple(status: int, payload: dict) -> tuple[int, str, dict[str, str], bytes]:
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    return status, "application/json", {"Cache-Control": "no-store"}, body


async def handle_tts_http(
    method: str,
    path: str,
    body: bytes,
    *,
    client_host: str | None,
    tts_service: NeuralTtsService | None = None,
) -> tuple[int, str, dict[str, str], bytes]:
    """Shared localhost-only HTTP handler for GET /v1/tts/voices and POST /v1/tts."""
    if not _is_loopback_host(client_host):
        return _json_response_tuple(403, {"error": "forbidden", "message": "TTS endpoint is localhost-only"})

    clean_path = (path or "").split("?", 1)[0]
    m = (method or "").upper()
    svc = tts_service or default_tts_service

    if m == "GET" and clean_path == "/v1/tts/voices":
        return _json_response_tuple(
            200,
            {
                "voices": list_neural_voices(),
                "default": DEFAULT_NEURAL_VOICE,
                "engines": {
                    "edge": True,
                    "kokoro": local_neural_tts.is_available(),
                },
            },
        )

    if m == "POST" and clean_path == "/v1/tts":
        if len(body) > _MAX_HTTP_BODY_BYTES:
            return _json_response_tuple(413, {"error": "payload_too_large", "message": "Request body too large"})
        try:
            data = json.loads(body.decode("utf-8")) if body else {}
        except Exception:
            return _json_response_tuple(400, {"error": "bad_request", "message": "Invalid JSON body"})
        if not isinstance(data, dict):
            return _json_response_tuple(400, {"error": "bad_request", "message": "JSON body must be an object"})
        text = data.get("text")
        voice = data.get("voice")
        rate = data.get("rate", 0)
        engine = data.get("engine", DEFAULT_TTS_ENGINE)
        try:
            result = await svc.synthesize(text, voice=voice, rate=rate, engine=engine)
        except ValueError as exc:
            return _json_response_tuple(400, {"error": "bad_request", "message": str(exc)})
        except NeuralTtsUnavailable as exc:
            return _json_response_tuple(503, {"error": "tts_unavailable", "message": str(exc)})
        except Exception as exc:
            return _json_response_tuple(
                503, {"error": "tts_unavailable", "message": f"TTS synthesis failed: {type(exc).__name__}"}
            )
        headers = {
            "X-Updraft-Voice": result.voice,
            "X-Updraft-Engine": result.engine,
            "X-Updraft-Cache": result.cache_state,
            "Cache-Control": "no-store",
        }
        return 200, result.content_type, headers, result.audio

    if clean_path in {"/v1/tts", "/v1/tts/voices"}:
        return _json_response_tuple(405, {"error": "method_not_allowed", "message": f"Method {m} not allowed"})
    return _json_response_tuple(404, {"error": "not_found", "message": "Not found"})


def create_http_app(tts_service: NeuralTtsService | None = None) -> Starlette:
    """Create the Starlette ASGI app exposing POST /v1/tts and GET /v1/tts/voices."""
    svc = tts_service or default_tts_service

    async def _tts_endpoint(request: StarletteRequest) -> StarletteResponse:
        client_host = request.client.host if request.client else None
        body = await request.body()
        status, content_type, headers, payload = await handle_tts_http(
            request.method,
            request.url.path,
            body,
            client_host=client_host,
            tts_service=svc,
        )
        return StarletteResponse(content=payload, status_code=status, media_type=content_type, headers=headers)

    return Starlette(
        routes=[
            Route("/v1/tts", _tts_endpoint, methods=["POST"]),
            Route("/v1/tts/voices", _tts_endpoint, methods=["GET"]),
        ]
    )


http_app = create_http_app()


def _format_http_response(status: int, content_type: str, headers: dict[str, str], body: bytes) -> bytes:
    try:
        reason = http.HTTPStatus(status).phrase
    except ValueError:
        reason = "OK"
    lines = [
        f"HTTP/1.1 {status} {reason}",
        f"Content-Type: {content_type}",
        f"Content-Length: {len(body)}",
        "Connection: close",
    ]
    for k, v in headers.items():
        clean_k = str(k).replace("\r", "").replace("\n", "")
        clean_v = str(v).replace("\r", "").replace("\n", "")
        lines.append(f"{clean_k}: {clean_v}")
    head = ("\r\n".join(lines) + "\r\n\r\n").encode("latin-1")
    return head + body


class _HttpAwareConnection(ServerConnection):
    """WebSocket ServerConnection that also serves localhost HTTP /v1/tts routes on the same port."""

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self._http_mode: str = "detect"  # detect | ws | http
        self._http_buf = bytearray()
        self._http_headers_parsed = False
        self._http_method = ""
        self._http_path = ""
        self._http_content_length = 0
        self._http_body_offset = 0
        self._http_error: tuple[int, dict] | None = None
        self._http_ready: asyncio.Future[None] = self.loop.create_future()

    def _finish_http_ready(self) -> None:
        if not self._http_ready.done():
            self._http_ready.set_result(None)

    def data_received(self, data: bytes) -> None:
        if self._http_mode == "ws":
            super().data_received(data)
            return

        if self._http_mode == "detect":
            self._http_buf.extend(data)
            # Check if the buffered bytes can still match one of our HTTP TTS prefixes.
            buf_bytes = bytes(self._http_buf)
            possible = any(
                buf_bytes.startswith(p) or p.startswith(buf_bytes) for p in _TTS_HTTP_PREFIXES
            )
            if not possible:
                self._http_mode = "ws"
                raw = bytes(self._http_buf)
                self._http_buf.clear()
                super().data_received(raw)
                return
            if not any(buf_bytes.startswith(p) for p in _TTS_HTTP_PREFIXES):
                return  # Wait for a few more bytes of the request line.
            self._http_mode = "http"

        else:
            self._http_buf.extend(data)

        self._parse_http_buffer()

    def _parse_http_buffer(self) -> None:
        if self._http_ready.done():
            return
        if not self._http_headers_parsed:
            sep = self._http_buf.find(b"\r\n\r\n")
            if sep == -1:
                if len(self._http_buf) > _MAX_HTTP_HEADER_BYTES:
                    self._http_error = (431, {"error": "headers_too_large", "message": "HTTP headers too large"})
                    self._finish_http_ready()
                return
            head_raw = bytes(self._http_buf[:sep])
            self._http_body_offset = sep + 4
            lines = head_raw.split(b"\r\n")
            parts = lines[0].split(b" ")
            if len(parts) < 2:
                self._http_error = (400, {"error": "bad_request", "message": "Malformed HTTP request line"})
                self._finish_http_ready()
                return
            self._http_method = parts[0].decode("ascii", "replace").upper()
            self._http_path = parts[1].decode("ascii", "replace")
            headers: dict[str, str] = {}
            for line in lines[1:]:
                if b":" in line:
                    k, v = line.split(b":", 1)
                    headers[k.decode("latin-1").strip().lower()] = v.decode("latin-1").strip()
            cl_raw = headers.get("content-length")
            if cl_raw is not None:
                try:
                    cl = int(cl_raw)
                    if cl < 0:
                        raise ValueError
                except ValueError:
                    self._http_error = (400, {"error": "bad_request", "message": "Invalid Content-Length"})
                    self._finish_http_ready()
                    return
                if cl > _MAX_HTTP_BODY_BYTES:
                    self._http_error = (413, {"error": "payload_too_large", "message": "Request body too large"})
                    self._finish_http_ready()
                    return
                self._http_content_length = cl
            else:
                self._http_content_length = 0
            self._http_headers_parsed = True
            # .NET HttpWebRequest/HttpClient may send Expect: 100-continue before posting JSON.
            if headers.get("expect", "").lower() == "100-continue" and self.transport is not None:
                self.transport.write(b"HTTP/1.1 100 Continue\r\n\r\n")

        if len(self._http_buf) - self._http_body_offset >= self._http_content_length:
            self._finish_http_ready()

    async def handshake(self, process_request=None, process_response=None, server_header=None) -> None:
        await asyncio.wait(
            [self.request_rcvd, self._http_ready, self.connection_lost_waiter],
            return_when=asyncio.FIRST_COMPLETED,
        )
        if self._http_mode != "http":
            await super().handshake(process_request, process_response, server_header)
            return

        if not self._http_ready.done() and not self.connection_lost_waiter.done():
            await asyncio.wait(
                [self._http_ready, self.connection_lost_waiter],
                return_when=asyncio.FIRST_COMPLETED,
            )
        if not self._http_ready.done():
            return

        if self._http_error is not None:
            status, payload_dict = self._http_error
            status, content_type, headers, payload = _json_response_tuple(status, payload_dict)
        else:
            peer = self.transport.get_extra_info("peername") if self.transport is not None else None
            client_host = peer[0] if isinstance(peer, tuple) and peer else None
            body = bytes(self._http_buf[self._http_body_offset : self._http_body_offset + self._http_content_length])
            status, content_type, headers, payload = await handle_tts_http(
                self._http_method,
                self._http_path,
                body,
                client_host=client_host,
            )

        if self.transport is not None and not self.transport.is_closing():
            self.transport.write(_format_http_response(status, content_type, headers, payload))
            self.transport.close()
            try:
                await asyncio.wait_for(asyncio.shield(self.connection_lost_waiter), timeout=2.0)
            except (TimeoutError, asyncio.CancelledError):
                pass


async def serve(host, port, cfg):
    hub = Hub(cfg)
    path = socket_path(port)
    async with listen(
        hub.websocket,
        host,
        port,
        max_size=8 << 20,
        origins=[None],
        logger=ws_logger(),
        create_connection=_HttpAwareConnection,
        open_timeout=15,
    ) as ws_server:
        actual_port = port
        try:
            if actual_port == 0 and ws_server.sockets:
                actual_port = ws_server.sockets[0].getsockname()[1]
        except Exception:
            pass
        if sys.platform == "win32":
            control = await _start_windows_control(hub, path, ws_port=actual_port)
        else:
            control = await asyncio.start_unix_server(hub.control, path)
        async with control:
            await asyncio.Future()
