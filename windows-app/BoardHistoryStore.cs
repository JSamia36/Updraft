using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    public sealed class SavedBoardPoint
    {
        public float X;
        public float Y;
    }

    public sealed class SavedBoardCmd
    {
        public string Verb = "";
        public double X;
        public double Y;
        public double W;
        public double H;
        public double Rx;
        public double Ry;
        public double X1;
        public double Y1;
        public double X2;
        public double Y2;
        public string Text = "";
        public string ColorName = "cyan";
        public string SizeName = "md";
        public bool Curved;
        public List<SavedBoardPoint> Points = new List<SavedBoardPoint>();

        public static SavedBoardCmd FromWhiteboardCommand(WhiteboardCommand cmd)
        {
            if (cmd == null) return null;
            var saved = new SavedBoardCmd
            {
                Verb = cmd.Verb ?? "",
                X = cmd.X,
                Y = cmd.Y,
                W = cmd.W,
                H = cmd.H,
                Rx = cmd.Rx,
                Ry = cmd.Ry,
                X1 = cmd.X1,
                Y1 = cmd.Y1,
                X2 = cmd.X2,
                Y2 = cmd.Y2,
                Text = cmd.Text ?? "",
                ColorName = string.IsNullOrEmpty(cmd.ColorName) ? "cyan" : cmd.ColorName,
                SizeName = string.IsNullOrEmpty(cmd.SizeName) ? "md" : cmd.SizeName,
                Curved = cmd.Curved,
                Points = new List<SavedBoardPoint>()
            };
            if (cmd.Points != null)
            {
                for (int i = 0; i < cmd.Points.Count; i++)
                {
                    saved.Points.Add(new SavedBoardPoint { X = cmd.Points[i].X, Y = cmd.Points[i].Y });
                }
            }
            return saved;
        }

        public WhiteboardCommand ToWhiteboardCommand()
        {
            var cmd = new WhiteboardCommand
            {
                Verb = Verb ?? "",
                X = X,
                Y = Y,
                W = W,
                H = H,
                Rx = Rx,
                Ry = Ry,
                X1 = X1,
                Y1 = Y1,
                X2 = X2,
                Y2 = Y2,
                Text = Text ?? "",
                ColorName = string.IsNullOrEmpty(ColorName) ? "cyan" : ColorName,
                SizeName = string.IsNullOrEmpty(SizeName) ? "md" : SizeName,
                Curved = Curved,
                Points = new List<PointF>()
            };
            if (Points != null)
            {
                for (int i = 0; i < Points.Count; i++)
                {
                    if (Points[i] != null)
                    {
                        cmd.Points.Add(new PointF(Points[i].X, Points[i].Y));
                    }
                }
            }
            return cmd;
        }
    }

    public sealed class SavedBoardStep
    {
        public string Narration = "";
        public bool StartsFreshPage;
        public bool IsClarification;
        public string StepBadgeLabel = "";
        public List<SavedBoardCmd> Commands = new List<SavedBoardCmd>();
    }

    public sealed class SavedBoardSession
    {
        public string Id = "";
        public string Title = "";
        public string SavedUtc = "";
        public List<SavedBoardStep> Steps = new List<SavedBoardStep>();
        public int StepCount;
    }

    /// <summary>
    /// Persists up to 40 recent Updraft Board visual tutor sessions in ~/.freefall/board-sessions.json.
    /// </summary>
    public static class BoardHistoryStore
    {
        public const int MaxSessions = 40;

        private static readonly object FileLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer
        {
            MaxJsonLength = 32 * 1024 * 1024
        };

        public static string StorePath
        {
            get { return Path.Combine(SecureConfig.DataDir, "board-sessions.json"); }
        }

        public static List<SavedBoardSession> Load()
        {
            return Load(StorePath);
        }

        public static List<SavedBoardSession> Load(string filePath)
        {
            lock (FileLock)
            {
                return LoadLocked(filePath);
            }
        }

        public static SavedBoardSession SaveSession(SavedBoardSession session)
        {
            return SaveSession(session, StorePath);
        }

        public static SavedBoardSession SaveSession(SavedBoardSession session, string filePath)
        {
            if (session == null) return null;
            lock (FileLock)
            {
                SavedBoardSession normalized = NormalizeSession(session);
                List<SavedBoardSession> list = LoadLocked(filePath);

                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] != null && string.Equals(list[i].Id, normalized.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        list.RemoveAt(i);
                    }
                }

                list.Insert(0, normalized);
                if (list.Count > MaxSessions)
                {
                    list.RemoveRange(MaxSessions, list.Count - MaxSessions);
                }

                WriteLocked(list, filePath);
                return normalized;
            }
        }

        public static bool Delete(string id)
        {
            return Delete(id, StorePath);
        }

        public static bool Delete(string id, string filePath)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            lock (FileLock)
            {
                List<SavedBoardSession> list = LoadLocked(filePath);
                int before = list.Count;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] != null && string.Equals(list[i].Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        list.RemoveAt(i);
                    }
                }
                if (list.Count == before) return false;
                WriteLocked(list, filePath);
                return true;
            }
        }

        public static void Clear()
        {
            Clear(StorePath);
        }

        public static void Clear(string filePath)
        {
            lock (FileLock)
            {
                WriteLocked(new List<SavedBoardSession>(), filePath);
            }
        }

        private static List<SavedBoardSession> LoadLocked(string filePath)
        {
            var result = new List<SavedBoardSession>();
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    return result;
                }
                string text = File.ReadAllText(filePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(text)) return result;
                var raw = Json.Deserialize<List<SavedBoardSession>>(text);
                if (raw == null) return result;
                for (int i = 0; i < raw.Count && result.Count < MaxSessions; i++)
                {
                    if (raw[i] != null)
                    {
                        result.Add(NormalizeSession(raw[i]));
                    }
                }
            }
            catch { }
            return result;
        }

        private static void WriteLocked(List<SavedBoardSession> sessions, string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string payload = Json.Serialize(sessions ?? new List<SavedBoardSession>());
            string tmpPath = filePath + ".tmp";
            File.WriteAllText(tmpPath, payload, Encoding.UTF8);
            if (File.Exists(filePath))
            {
                File.Copy(tmpPath, filePath, true);
                try { File.Delete(tmpPath); } catch { }
            }
            else
            {
                File.Move(tmpPath, filePath);
            }
        }

        private static SavedBoardSession NormalizeSession(SavedBoardSession src)
        {
            var steps = new List<SavedBoardStep>();
            if (src.Steps != null)
            {
                for (int i = 0; i < src.Steps.Count; i++)
                {
                    SavedBoardStep st = src.Steps[i];
                    if (st == null) continue;
                    var cmds = new List<SavedBoardCmd>();
                    if (st.Commands != null)
                    {
                        for (int c = 0; c < st.Commands.Count; c++)
                        {
                            SavedBoardCmd cmd = st.Commands[c];
                            if (cmd == null) continue;
                            var pts = new List<SavedBoardPoint>();
                            if (cmd.Points != null)
                            {
                                for (int p = 0; p < cmd.Points.Count; p++)
                                {
                                    if (cmd.Points[p] != null)
                                    {
                                        pts.Add(new SavedBoardPoint { X = cmd.Points[p].X, Y = cmd.Points[p].Y });
                                    }
                                }
                            }
                            cmds.Add(new SavedBoardCmd
                            {
                                Verb = cmd.Verb ?? "",
                                X = cmd.X,
                                Y = cmd.Y,
                                W = cmd.W,
                                H = cmd.H,
                                Rx = cmd.Rx,
                                Ry = cmd.Ry,
                                X1 = cmd.X1,
                                Y1 = cmd.Y1,
                                X2 = cmd.X2,
                                Y2 = cmd.Y2,
                                Text = cmd.Text ?? "",
                                ColorName = string.IsNullOrEmpty(cmd.ColorName) ? "cyan" : cmd.ColorName,
                                SizeName = string.IsNullOrEmpty(cmd.SizeName) ? "md" : cmd.SizeName,
                                Curved = cmd.Curved,
                                Points = pts
                            });
                        }
                    }
                    steps.Add(new SavedBoardStep
                    {
                        Narration = st.Narration ?? "",
                        StartsFreshPage = st.StartsFreshPage,
                        IsClarification = st.IsClarification,
                        StepBadgeLabel = st.StepBadgeLabel ?? "",
                        Commands = cmds
                    });
                }
            }

            string id = string.IsNullOrWhiteSpace(src.Id) ? Guid.NewGuid().ToString("N") : src.Id.Trim();
            string title = string.IsNullOrWhiteSpace(src.Title) ? "Updraft Board Session" : src.Title.Trim();
            string savedUtc = string.IsNullOrWhiteSpace(src.SavedUtc)
                ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                : src.SavedUtc.Trim();

            return new SavedBoardSession
            {
                Id = id,
                Title = title,
                SavedUtc = savedUtc,
                Steps = steps,
                StepCount = steps.Count
            };
        }

        public static bool SelfTest(out string error)
        {
            error = null;
            string tmpFile = Path.Combine(Path.GetTempPath(), "updraft-board-history-selftest-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                // 1. Round-trip with steps, commands, and plot points.
                var sample = new SavedBoardSession
                {
                    Id = "sess-1",
                    Title = "Quadratic Formula",
                    SavedUtc = "2026-12-16T12:00:00Z",
                    Steps = new List<SavedBoardStep>
                    {
                        new SavedBoardStep
                        {
                            Narration = "Plot y = x^2",
                            StartsFreshPage = true,
                            IsClarification = false,
                            StepBadgeLabel = "Step 1",
                            Commands = new List<SavedBoardCmd>
                            {
                                new SavedBoardCmd
                                {
                                    Verb = "wb_text",
                                    X = 120,
                                    Y = 80,
                                    Text = "y = x^2",
                                    ColorName = "yellow",
                                    SizeName = "lg"
                                },
                                new SavedBoardCmd
                                {
                                    Verb = "wb_plot",
                                    ColorName = "cyan",
                                    Text = "parabola",
                                    Points = new List<SavedBoardPoint>
                                    {
                                        new SavedBoardPoint { X = 100f, Y = 400f },
                                        new SavedBoardPoint { X = 300f, Y = 200f },
                                        new SavedBoardPoint { X = 500f, Y = 400f }
                                    }
                                }
                            }
                        }
                    }
                };

                SaveSession(sample, tmpFile);
                List<SavedBoardSession> loaded = Load(tmpFile);
                if (loaded.Count != 1)
                {
                    error = "Expected 1 loaded session, got " + loaded.Count;
                    return false;
                }
                SavedBoardSession got = loaded[0];
                if (got.Id != "sess-1" || got.Title != "Quadratic Formula" || got.StepCount != 1 || got.Steps.Count != 1)
                {
                    error = "Session metadata mismatch after round-trip";
                    return false;
                }
                if (got.Steps[0].Commands.Count != 2 || got.Steps[0].Commands[1].Points.Count != 3)
                {
                    error = "Board command / points mismatch after round-trip";
                    return false;
                }
                WhiteboardCommand wbCmd = got.Steps[0].Commands[1].ToWhiteboardCommand();
                if (wbCmd.Verb != "wb_plot" || wbCmd.Points.Count != 3 || Math.Abs(wbCmd.Points[1].X - 300f) > 0.01f)
                {
                    error = "ToWhiteboardCommand conversion failed";
                    return false;
                }

                // 2. Max-40 eviction test (save 45 unique sessions, confirm newest 40 survive).
                Clear(tmpFile);
                for (int i = 1; i <= 45; i++)
                {
                    SaveSession(new SavedBoardSession
                    {
                        Id = "evict-" + i,
                        Title = "Lesson " + i,
                        Steps = new List<SavedBoardStep>
                        {
                            new SavedBoardStep { Narration = "Step " + i }
                        }
                    }, tmpFile);
                }

                List<SavedBoardSession> capped = Load(tmpFile);
                if (capped.Count != MaxSessions)
                {
                    error = "Expected max " + MaxSessions + " sessions after eviction, got " + capped.Count;
                    return false;
                }
                if (capped[0].Id != "evict-45" || capped[MaxSessions - 1].Id != "evict-6")
                {
                    error = "Unexpected eviction ordering: first=" + capped[0].Id + " last=" + capped[MaxSessions - 1].Id;
                    return false;
                }

                // 3. Delete & Clear test.
                if (!Delete("evict-45", tmpFile))
                {
                    error = "Delete returned false for existing session";
                    return false;
                }
                if (Load(tmpFile).Count != MaxSessions - 1)
                {
                    error = "Delete did not remove session";
                    return false;
                }
                Clear(tmpFile);
                if (Load(tmpFile).Count != 0)
                {
                    error = "Clear did not empty session store";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                try { if (File.Exists(tmpFile + ".tmp")) File.Delete(tmpFile + ".tmp"); } catch { }
            }
        }
    }
}
