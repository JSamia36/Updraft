//! A disposable fixture snapshot, deliberately separate from the normal backend.
use std::fs::OpenOptions;
use std::io::Write;
use std::path::{Component, Path, PathBuf, Prefix};
use std::time::{Duration, Instant};
use freefall_client_core::privacy::ProcessProbe;
use windows::{
    Graphics::Capture::{Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession},
    Graphics::DirectX::{Direct3D11::IDirect3DDevice, DirectXPixelFormat},
    Win32::{
        Foundation::{HMODULE, HWND, RECT},
        Graphics::{
            Direct3D::{D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP},
            Direct3D11::*,
            Dwm::{DWMWA_CLOAKED, DwmGetWindowAttribute},
            Dxgi::{Common::DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ERROR_WAS_STILL_DRAWING, IDXGIAdapter, IDXGIDevice},
        },
        Storage::FileSystem::GetDriveTypeW,
        System::WinRT::{
            Direct3D11::{CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess},
            Graphics::Capture::IGraphicsCaptureItemInterop,
            RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize,
        },
        UI::WindowsAndMessaging::{
            GA_ROOT, GetAncestor, GetWindowRect, GetWindowTextW, GetWindowThreadProcessId,
            IsIconic, IsWindow, IsWindowVisible,
        },
    },
    core::{Interface, PCWSTR, factory},
};

const PREFIX: &str = "Freefall Capture Fixture ";
const TIMEOUT: Duration = Duration::from_secs(3);

fn valid_title(title: &[u16]) -> bool {
    let Ok(title) = String::from_utf16(title) else { return false };
    let Some(s) = title.strip_prefix(PREFIX) else { return false };
    match s.len() {
        32 => s.bytes().all(|b| b.is_ascii_hexdigit()),
        36 => s.bytes().enumerate().all(|(i,b)| if matches!(i,8|13|18|23) { b == b'-' } else { b.is_ascii_hexdigit() }),
        _ => false,
    }
}

struct Target { hwnd: HWND, pid: u32, created: u64 }
impl Target {
    fn parse(pid: &str, created: &str, raw_handle: &str) -> Result<Self, String> {
        let pid: u32 = pid.parse().map_err(|_| "invalid fixture pid")?;
        let created: u64 = created.parse().map_err(|_| "invalid creation FILETIME")?;
        let raw_handle: usize = raw_handle.parse().map_err(|_| "invalid decimal fixture HWND")?;
        if pid == 0 || created == 0 || raw_handle == 0 { return Err("zero fixture identity is not allowed".into()); }
        Ok(Self { hwnd: HWND(raw_handle as *mut core::ffi::c_void), pid, created })
    }

    fn validate(&self) -> Result<(Vec<u16>, RECT), String> {
        if crate::proc::WinProbe.start_time(self.pid) != Some(self.created) {
            return Err("fixture process is not live or creation time did not match".into());
        }
        let (mut pid, mut title, mut rect, mut cloaked) = (0u32, [0u16; 128], RECT::default(), 0u32);
        unsafe {
            if !IsWindow(Some(self.hwnd)).as_bool() || GetAncestor(self.hwnd, GA_ROOT) != self.hwnd ||
                !IsWindowVisible(self.hwnd).as_bool() || IsIconic(self.hwnd).as_bool() ||
                GetWindowThreadProcessId(self.hwnd, Some(&mut pid)) == 0 || pid != self.pid {
                return Err("fixture handle is not a visible native top-level window of the bound process".into());
            }
            DwmGetWindowAttribute(self.hwnd, DWMWA_CLOAKED, (&mut cloaked as *mut u32).cast(), 4)
                .map_err(|e| format!("could not confirm fixture visibility: {e}"))?;
            if cloaked != 0 { return Err("fixture is cloaked".into()); }
            GetWindowRect(self.hwnd, &mut rect).map_err(|e| format!("window geometry: {e}"))?;
            let n = GetWindowTextW(self.hwnd, &mut title);
            if n <= 0 || !valid_title(&title[..n as usize]) { return Err("not a disposable fixture title".into()); }
            Ok((title[..n as usize].to_vec(), rect))
        }
    }
    fn unchanged(&self, initial: &(Vec<u16>, RECT)) -> Result<(), String> {
        let now = self.validate()?;
        if now.0 != initial.0 || now.1 != initial.1 { return Err("fixture identity or geometry changed; no frame emitted".into()); }
        Ok(())
    }
}

struct Apartment;
impl Drop for Apartment { fn drop(&mut self) { unsafe { RoUninitialize() }; } }
struct Pool(Direct3D11CaptureFramePool);
impl Drop for Pool { fn drop(&mut self) { let _ = self.0.Close(); } }
struct Session(GraphicsCaptureSession);
impl Drop for Session { fn drop(&mut self) { let _ = self.0.Close(); } }

fn d3d() -> windows::core::Result<(ID3D11Device, ID3D11DeviceContext)> {
    let mut out = Err(windows::core::Error::from(windows::Win32::Foundation::E_FAIL));
    // WARP is only a graphics device; both paths still capture the exact same HWND.
    for driver in [D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP] {
        let (mut dev, mut ctx) = (None, None);
        let r = unsafe { D3D11CreateDevice(None::<&IDXGIAdapter>, driver, HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, None, D3D11_SDK_VERSION, Some(&mut dev), None, Some(&mut ctx)) };
        if let (Ok(()), Some(dev), Some(ctx)) = (r.clone(), dev, ctx) { return Ok((dev, ctx)); }
        if let Err(e) = r { out = Err(e); }
    }
    out
}

fn win<T>(value: windows::core::Result<T>) -> Result<T, String> { value.map_err(|e| e.to_string()) }

fn capture(target: &Target, initial: &(Vec<u16>, RECT)) -> Result<Vec<u8>, String> {
    target.unchanged(initial)?;
    win(unsafe { RoInitialize(RO_INIT_MULTITHREADED) })?;
    let _apartment = Apartment;
    if !win(GraphicsCaptureSession::IsSupported())? { return Err("Windows Graphics Capture is unavailable".into()); }
    let (device, context) = win(d3d())?;
    let dxgi: IDXGIDevice = win(device.cast())?;
    let device_rt: IDirect3DDevice = win(win(unsafe { CreateDirect3D11DeviceFromDXGIDevice(&dxgi) })?.cast())?;
    let interop = win(factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>())?;
    let item: GraphicsCaptureItem = win(unsafe { interop.CreateForWindow(target.hwnd) })?;
    let size = win(item.Size())?;
    if size.Width <= 0 || size.Height <= 0 || size.Width > 1800 || size.Height > 1400 {
        return Err("fixture dimensions outside the snapshot limit".into());
    }
    let pool = Pool(win(Direct3D11CaptureFramePool::CreateFreeThreaded(&device_rt, DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size))?);
    let session = Session(win(pool.0.CreateCaptureSession(&item))?);
    win(session.0.SetIsCursorCaptureEnabled(false))?;
    // Older builds lack Session6; they do not offer secondary-window capture.
    let _ = session.0.SetIncludeSecondaryWindows(false);
    target.unchanged(initial)?;
    win(session.0.StartCapture())?;
    let limit = Instant::now() + TIMEOUT;
    let frame = loop {
        target.unchanged(initial)?;
        if Instant::now() >= limit { return Err("no frame arrived within three seconds".into()); }
        if let Ok(frame) = pool.0.TryGetNextFrame() { break frame; }
        std::thread::sleep(Duration::from_millis(20));
    };
    if win(frame.ContentSize())? != size { return Err("fixture frame size changed during capture".into()); }
    let access: IDirect3DDxgiInterfaceAccess = win(win(frame.Surface())?.cast())?;
    let texture: ID3D11Texture2D = win(unsafe { access.GetInterface() })?;
    let mut desc = D3D11_TEXTURE2D_DESC::default();
    unsafe { texture.GetDesc(&mut desc) };
    let (width, height) = (size.Width as usize, size.Height as usize);
    if desc.Width as usize != width || desc.Height as usize != height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM {
        return Err("fixture GPU surface does not match the requested frame".into());
    }
    desc.Usage = D3D11_USAGE_STAGING;
    desc.BindFlags = 0;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
    desc.MiscFlags = 0;
    let mut staging = None;
    win(unsafe { device.CreateTexture2D(&desc, None, Some(&mut staging)) })?;
    let staging = staging.ok_or("could not allocate fixture readback")?;
    unsafe { context.CopyResource(&staging, &texture); context.Flush(); }
    let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
    loop {
        if Instant::now() >= limit { return Err("timed out reading fixture frame".into()); }
        match unsafe { context.Map(&staging, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT.0 as u32, Some(&mut mapped)) } {
            Ok(()) => break,
            Err(e) if e.code() == DXGI_ERROR_WAS_STILL_DRAWING => std::thread::sleep(Duration::from_millis(5)),
            Err(e) => return Err(format!("fixture readback: {e}")),
        }
    }
    let result = if mapped.pData.is_null() || (mapped.RowPitch as usize) < width * 4 {
        Err("invalid fixture readback stride".into())
    } else {
        let raw = unsafe { std::slice::from_raw_parts(mapped.pData.cast::<u8>(), mapped.RowPitch as usize * height) };
        to_bmp(width, height, mapped.RowPitch as usize, raw)
    };
    unsafe { context.Unmap(&staging, 0); }
    let _ = frame.Close();
    target.unchanged(initial)?;
    result
}

fn to_bmp(width: usize, height: usize, pitch: usize, bgra: &[u8]) -> Result<Vec<u8>, String> {
    let row = (width * 3 + 3) & !3;
    let payload = row * height;
    let mut bytes = vec![0u8; 54 + payload];
    bytes[..2].copy_from_slice(b"BM");
    bytes[2..6].copy_from_slice(&((54 + payload) as u32).to_le_bytes());
    bytes[10..14].copy_from_slice(&54u32.to_le_bytes());
    bytes[14..18].copy_from_slice(&40u32.to_le_bytes());
    bytes[18..22].copy_from_slice(&(width as i32).to_le_bytes());
    bytes[22..26].copy_from_slice(&(height as i32).to_le_bytes());
    bytes[26..28].copy_from_slice(&1u16.to_le_bytes());
    bytes[28..30].copy_from_slice(&24u16.to_le_bytes());
    bytes[34..38].copy_from_slice(&(payload as u32).to_le_bytes());
    let mut any_pixel = false;
    for y in 0..height {
        let src = &bgra[y*pitch..y*pitch + width*4];
        let off = 54 + (height - 1 - y)*row;
        for (s, d) in src.chunks_exact(4).zip(bytes[off..off + width*3].chunks_exact_mut(3)) {
            // Discard fully transparent pixels, including any RGB under transparency.
            if s[3] != 0 {
                d.copy_from_slice(&s[..3]);
                any_pixel |= s[..3] != [0,0,0];
            }
        }
    }
    if !any_pixel { return Err("fixture frame is blank; nothing was saved".into()); }
    Ok(bytes)
}

fn local_output(out: &Path) -> Result<PathBuf, String> {
    let name = out.file_name().and_then(|s| s.to_str()).ok_or("expected a BMP filename")?;
    if !name.to_ascii_lowercase().ends_with(".bmp") || name.contains(':') { return Err("expected an ordinary .bmp file".into()); }
    let parent = out.parent().filter(|p| !p.as_os_str().is_empty()).unwrap_or(Path::new("."));
    let parent = parent.canonicalize().map_err(|e| format!("output directory: {e}"))?;
    let drive = match parent.components().next() {
        Some(Component::Prefix(p)) => match p.kind() { Prefix::Disk(d) | Prefix::VerbatimDisk(d) => d, _ => return Err("output must be on a local fixed drive".into()) },
        _ => return Err("output must be on a local fixed drive".into()),
    };
    let root = [u16::from(drive), b':' as u16, b'\\' as u16, 0];
    if unsafe { GetDriveTypeW(PCWSTR(root.as_ptr())) } != 3 { return Err("output must be on a local fixed drive".into()); }
    let dest = parent.join(name);
    if dest.exists() { return Err("output already exists; refusing overwrite".into()); }
    Ok(dest)
}

fn run(args: &[String]) -> Result<(), String> {
    let [pid, created, raw_handle, output] = args else { return Err("usage: fixture-snapshot <pid> <creation-filetime-u64> <hwnd-decimal> <out.bmp>".into()); };
    let target = Target::parse(pid, created, raw_handle)?;
    crate::wnd::dpi_aware();
    let initial = target.validate()?;
    let output = local_output(Path::new(output))?;
    let bytes = capture(&target, &initial)?;
    target.unchanged(&initial)?;
    let mut file = OpenOptions::new().create_new(true).write(true).open(&output).map_err(|e| format!("open new BMP: {e}"))?;
    if let Err(e) = file.write_all(&bytes) {
        drop(file);
        let _ = std::fs::remove_file(&output);
        return Err(format!("write BMP: {e}"));
    }
    println!("fixture snapshot saved: {} bytes", bytes.len());
    Ok(())
}

pub fn dispatch(args: &[String]) -> i32 {
    match run(args) { Ok(()) => 0, Err(e) => { eprintln!("fixture-snapshot: {e}"); 2 } }
}


fn fixture_region(target: &Target) -> Result<[i32; 4], String> {
    use windows::Win32::Graphics::Dwm::DWMWA_EXTENDED_FRAME_BOUNDS;
    let mut rect = RECT::default();
    win(unsafe { DwmGetWindowAttribute(target.hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
        (&mut rect as *mut RECT).cast(), std::mem::size_of::<RECT>() as u32) })?;
    let w = rect.right.checked_sub(rect.left).ok_or("invalid fixture width")?;
    let h = rect.bottom.checked_sub(rect.top).ok_or("invalid fixture height")?;
    if w <= 0 || h <= 0 || w > 1800 || h > 1400 {
        return Err("fixture geometry outside the supported bounds".into());
    }
    Ok([rect.left, rect.top, w, h])
}

fn fixture_elements(args: &[String]) -> Result<serde_json::Value, String> {
    use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER};
    use windows::Win32::UI::Accessibility::{
        CUIAutomation, IUIAutomation, IUIAutomation2, IUIAutomationElement, IUIAutomationTreeWalker,
    };
    use freefall_client_core::privacy::{AxNode, TargetBinding, element_table};

    let [pid, created, hwnd] = args else {
        return Err("usage: fixture-elements <pid> <creation-filetime-u64> <hwnd-decimal>".into());
    };
    let target = Target::parse(pid, created, hwnd)?;
    crate::wnd::dpi_aware();
    let initial = target.validate()?;
    let region = fixture_region(&target)?;
    win(unsafe { RoInitialize(RO_INIT_MULTITHREADED) })?;
    let _apartment = Apartment;
    let automation: IUIAutomation = win(unsafe { CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER) })?;
    if let Ok(automation2) = automation.cast::<IUIAutomation2>() {
        win(unsafe { automation2.SetConnectionTimeout(350) })?;
        win(unsafe { automation2.SetTransactionTimeout(350) })?;
    }
    let walker = win(unsafe { automation.ControlViewWalker() })?;
    target.unchanged(&initial)?;
    // Do not request a cached subtree: prune secure and foreign nodes first.
    let root = win(unsafe { automation.ElementFromHandle(target.hwnd) })?;
    if win(unsafe { root.CurrentNativeWindowHandle() })? != target.hwnd {
        return Err("UI Automation did not return the validated fixture root".into());
    }
    let owner = TargetBinding { pid: target.pid, start_time: target.created };

    struct Reader<'a> {
        walker: &'a IUIAutomationTreeWalker,
        hwnd: HWND,
        owner: TargetBinding,
        region: [i32;4],
        remaining: usize,
        deadline: Instant,
    }
    impl Reader<'_> {
        fn walk(&mut self, el: &IUIAutomationElement, depth: usize) -> Result<Option<AxNode>, String> {
            if self.remaining == 0 || depth > 32 || Instant::now() >= self.deadline {
                return Err("fixture accessibility read exceeded its limits".into());
            }
            self.remaining -= 1;
            // No name, value or descendants of secure/unknown or foreign nodes.
            unsafe {
                if el.CurrentProcessId().ok() != Some(self.owner.pid as i32) ||
                    el.CurrentIsPassword().map(|v| v.as_bool()).unwrap_or(true) {
                    return Ok(None);
                }
                let hwnd = match el.CurrentNativeWindowHandle() { Ok(h) => h, Err(_) => return Ok(None) };
                if !hwnd.0.is_null() && GetAncestor(hwnd, GA_ROOT) != self.hwnd {
                    return Ok(None);
                }
                let mut children = Vec::new();
                if let Ok(mut child) = self.walker.GetFirstChildElement(el) {
                    loop {
                        if let Some(node) = self.walk(&child, depth + 1)? { children.push(node); }
                        let Ok(sibling) = self.walker.GetNextSiblingElement(&child) else { break };
                        child = sibling;
                    }
                }
                let rect = el.CurrentBoundingRectangle().unwrap_or_default();
                let [x, y, w, h] = self.region;
                // Clamp the rectangle to the captured fixture, not the monitor.
                let x0 = rect.left.clamp(x, x+w);
                let y0 = rect.top.clamp(y, y+h);
                let x1 = rect.right.clamp(x0, x+w);
                let y1 = rect.bottom.clamp(y0, y+h);
                let role = crate::uia::role(el.CurrentControlType().map(|t| t.0).unwrap_or_default());
                let title = el.CurrentName().ok().map(|s| String::from_utf16_lossy(&s))
                    .map(|t| t.chars().take(160).collect::<String>()).filter(|t| !t.is_empty());
                Ok(Some(AxNode {
                    owner: Some(self.owner),
                    role: role.into(),
                    title,
                    enabled: el.CurrentIsEnabled().map(|v| v.as_bool()).unwrap_or(false),
                    rect: [i64::from(x0-x), i64::from(y0-y), i64::from(x1-x0), i64::from(y1-y0)],
                    children,
                    ..Default::default()
                }))
            }
        }
    }

    let mut reader = Reader {
        walker: &walker, hwnd: target.hwnd, owner, region, remaining: 244,
        deadline: Instant::now() + Duration::from_secs(2),
    };
    let root = reader.walk(&root, 0)?.ok_or("fixture accessibility root was excluded")?;
    let (elements, truncated) = element_table(&[root], owner, [region[2] as u32, region[3] as u32]);
    let output = serde_json::json!({ "region": region, "elements": elements, "truncated": truncated });
    target.unchanged(&initial)?;
    if region != fixture_region(&target)? {
        return Err("fixture frame geometry changed during accessibility read".into());
    }
    Ok(output)
}

pub fn dispatch_elements(args: &[String]) -> i32 {
    match fixture_elements(args) {
        Ok(output) => { println!("{output}"); 0 },
        Err(e) => { eprintln!("fixture-elements: {e}"); 2 },
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn strict_title_nonce_and_no_suffix() {
        for (s, allowed) in [
            ("Freefall Capture Fixture 0123456789abcdef0123456789abcdef", true),
            ("Freefall Capture Fixture 01234567-89ab-cdef-0123-456789abcdef", true),
            ("Freefall Capture Fixture 0123456789abcdef0123456789abcdef extra", false),
            ("Freefall Capture Fixture A real app", false),
            ("Notepad", false),
        ] {
            assert_eq!(valid_title(&s.encode_utf16().collect::<Vec<_>>()), allowed, "{s}");
        }
    }
    #[test]
    fn bmp_is_bottom_up_and_redacts_transparency() {
        let raw = [12,34,56,255, 1,2,3,4, 200,100,50,0, 5,6,7,8];
        let data = to_bmp(1,2,8,&raw).unwrap();
        assert_eq!(&data[..2], b"BM");
        assert_eq!(&data[54..], &[0,0,0,0, 12,34,56,0]);
        assert!(to_bmp(1,1,4,&raw[8..12]).is_err());
    }
}
