using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FreefallWindows
{
    public static class Program
    {
        private const string SingleInstanceMutexName = "Local\\FreefallWindowsSingleInstance";
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PostMessageW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        public static readonly int ActivateMessageId = RegisterWindowMessageW("FreefallWindowsActivate");

        [STAThread]
        public static int Main(string[] args)
        {
            Win32.EnsureDpiAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ReportCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportCrash(e.ExceptionObject as Exception);

            if (args != null && args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                return RunSelfTest();
            }

            bool createdNew = false;
            using (var mutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    try { AllowSetForegroundWindow(-1); } catch { }
                    if (ActivateMessageId != 0)
                    {
                        try { PostMessageW(HWND_BROADCAST, ActivateMessageId, IntPtr.Zero, IntPtr.Zero); } catch { }
                    }
                    return 0;
                }

                try
                {
                    var bootSettings = SecureConfig.LoadSettings();
                    FreefallTheme.AcrylicEnabled = bootSettings.AcrylicBackdrop;
                    FreefallTheme.VisibleToCapture = bootSettings.LetModelSeeFreefall;
                    FreefallTheme.ApplyTheme(bootSettings.ThemeMode);
                    Application.Run(new MainForm());
                    GC.KeepAlive(mutex);
                    return 0;
                }
                catch (Exception ex)
                {
                    ReportCrash(ex);
                    return 1;
                }
            }
        }

        private static void ReportCrash(Exception ex)
        {
            if (ex == null) return;
            try
            {
                string log = Path.Combine(SecureConfig.DataDir, "windows-app-crash.log");
                File.AppendAllText(log, DateTime.Now.ToString("s") + " " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
            try
            {
                MessageBox.Show(
                    "Updraft hit an unexpected error:\n\n" + ex.Message + "\n\nFull details saved to ~/.freefall/windows-app-crash.log",
                    "Updraft for Windows",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }
            catch { }
        }

        private static int RunSelfTest()
        {
            try
            {
                var displays = Win32.ListDisplays();
                if (displays.Count == 0)
                {
                    Console.Error.WriteLine("FAIL: no displays detected");
                    return 2;
                }
                if (!SecureConfig.SelfTestDpapi())
                {
                    Console.Error.WriteLine("FAIL: DPAPI round-trip failed");
                    return 3;
                }

                // Verify Drop bezier flight math
                var flight = DropFlight.Plan(new PointF(100, 500), new PointF(700, 300), 0.0);
                PointF midPt; float tilt; float scale;
                flight.Pose(flight.Duration * 0.5, out midPt, out tilt, out scale);
                if (midPt.Y >= 400f)
                {
                    Console.Error.WriteLine("FAIL: Drop flight did not arc upward");
                    return 11;
                }

                // Verify BrainHost.DetectCliStatuses + single-instance window message registration
                var cliInfo = BrainHost.DetectCliStatuses();
                if (cliInfo == null || ActivateMessageId == 0)
                {
                    Console.Error.WriteLine("FAIL: DetectCliStatuses or RegisterWindowMessageW failed");
                    return 22;
                }

                // Verify FreefallSlider, DarkTextField, and FreefallButton BadgeColor / IsLinkStyle
                using (var slider = new FreefallSlider { Minimum = -10, Maximum = 10, Value = 0 })
                using (var field = new DarkTextField { PlaceholderText = "Enter key...", UseSystemPasswordChar = true })
                using (var btn = new FreefallButton { Text = "Models", Icon = FreefallIconGlyph.Cpu, BadgeColor = FreefallTheme.Sky, IsLinkStyle = false })
                using (var linkBtn = new FreefallButton { Text = "Add key", IsLinkStyle = true, TextColor = FreefallTheme.CanopyDark })
                using (var testBmp = new Bitmap(220, 40))
                {
                    int changedCount = 0;
                    slider.ValueChanged += delegate { changedCount++; };
                    slider.Value = 25; // should clamp to 10
                    if (slider.Value != 10 || changedCount != 1)
                    {
                        Console.Error.WriteLine("FAIL: FreefallSlider clamp or ValueChanged failed");
                        return 23;
                    }
                    slider.SetValueSilent(-3);
                    if (slider.Value != -3 || changedCount != 1)
                    {
                        Console.Error.WriteLine("FAIL: FreefallSlider SetValueSilent failed");
                        return 23;
                    }

                    field.Text = "sk-test-123";
                    if (field.Text != "sk-test-123" || !field.UseSystemPasswordChar || field.PlaceholderText != "Enter key...")
                    {
                        Console.Error.WriteLine("FAIL: DarkTextField round-trip failed");
                        return 24;
                    }

                    slider.DrawToBitmap(testBmp, new Rectangle(0, 0, slider.Width, slider.Height));
                    btn.DrawToBitmap(testBmp, new Rectangle(0, 0, btn.Width, btn.Height));
                    linkBtn.DrawToBitmap(testBmp, new Rectangle(0, 0, linkBtn.Width, linkBtn.Height));
                    using (var g = Graphics.FromImage(testBmp))
                    {
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(2, 2, 16, 16), "done", 0.0);
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(22, 2, 16, 16), "active", 0.5);
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(42, 2, 16, 16), "waiting", 0.0);
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(62, 2, 16, 16), "failed", 0.0);
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(82, 2, 16, 16), "todo", 0.0);
                    }
                }

                using (var overlay = new OverlayForm())
                {
                    if (!overlay.VerifyClickThroughStyles())
                    {
                        Console.Error.WriteLine("FAIL: layered alpha overlay click-through styles invalid");
                        return 4;
                    }
                    string nonFullDetail;
                    if (!overlay.VerifyNonFullscreenBounds(out nonFullDetail))
                    {
                        Console.Error.WriteLine("FAIL: overlay non-fullscreen bounds invalid: " + nonFullDetail);
                        return 84;
                    }

                    // Test Epic Pen user stroke + AI highlight + Undo + Clear
                    overlay.AddMark(new ScreenMark
                    {
                        Kind = MarkKind.FreehandHighlighter,
                        Points = new List<Point> { new Point(120, 120), new Point(260, 120), new Point(340, 130) },
                        Color = FreefallTheme.Yellow,
                        FromUser = true
                    });
                    overlay.StepFrame();

                    using (var capturer = new ScreenCapturer(overlay.SnapshotUserMarks))
                    {
                        var frame = capturer.CaptureIfChanged(0, 0.1, true);
                        if (frame == null || frame.JpegBytes == null || frame.JpegBytes.Length < 100)
                        {
                            Console.Error.WriteLine("FAIL: screen capture with user ink returned empty JPEG");
                            return 7;
                        }
                        byte[] packed = ProtocolClient.PackMedia(1, 1.5, 42, frame.JpegBytes, 0, frame.JpegBytes.Length);
                        if (packed.Length != 13 + frame.JpegBytes.Length || packed[0] != 1)
                        {
                            Console.Error.WriteLine("FAIL: media header pack failed");
                            return 8;
                        }

                        overlay.UndoLastUserMark();
                        if (overlay.MarkCount != 0)
                        {
                            Console.Error.WriteLine("FAIL: Epic Pen undo failed");
                            return 12;
                        }

                        // Verify Guide mode hard-refuses mutating commands and flies the Drop on highlight
                        var exec = new InputExecutor(capturer, overlay);
                        var denied = exec.Execute("click 100 100", "guide", frame.Seq, true);
                        if (denied.Ok || denied.Error != "guide_mode")
                        {
                            Console.Error.WriteLine("FAIL: Guide mode did not refuse click");
                            return 9;
                        }
                        var allowed = exec.Execute("highlight 50 50 120 40", "guide", frame.Seq, false);
                        if (!allowed.Ok || overlay.MarkCount != 1 || overlay.Buddy.Flight == null)
                        {
                            Console.Error.WriteLine("FAIL: Guide mode highlight/flight failed");
                            return 10;
                        }
                        overlay.StepFrame();
                        overlay.ClearMarks();
                        if (overlay.MarkCount != 0)
                        {
                            Console.Error.WriteLine("FAIL: overlay clear failed");
                            return 6;
                        }

                        // Verify Wave 8A/8B: BuddyBubble transcript expiration, DismissTranscriptBubble & OverlayForm.AddTargetPreview
                        var testBubble = new BuddyBubble { Text = "click the save button", IsTranscript = true, StartTime = 1.0 };
                        double holdMid = 1.0 + BuddyBubble.TranscriptHoldSeconds * 0.5;
                        double afterFade = 1.0 + BuddyBubble.TranscriptHoldSeconds + BuddyBubble.TranscriptFadeSeconds + 0.05;
                        if (Math.Abs(testBubble.Opacity(holdMid) - 1.0) > 0.001 || testBubble.Expired(holdMid) ||
                            testBubble.Opacity(afterFade) > 0.001 || !testBubble.Expired(afterFade))
                        {
                            Console.Error.WriteLine("FAIL: BuddyBubble transcript expiration timing invalid");
                            return 58;
                        }
                        overlay.Buddy.ShowTranscript("transient user speech");
                        if (overlay.Buddy.Bubble == null || !overlay.Buddy.Bubble.IsTranscript)
                        {
                            Console.Error.WriteLine("FAIL: BuddyAnimator.ShowTranscript did not set transcript bubble");
                            return 59;
                        }
                        overlay.Buddy.DismissTranscriptBubble();
                        if (overlay.Buddy.Bubble != null)
                        {
                            Console.Error.WriteLine("FAIL: BuddyAnimator.DismissTranscriptBubble did not clear transcript bubble");
                            return 60;
                        }
                        overlay.Buddy.ShowSay("assistant reply");
                        overlay.Buddy.DismissTranscriptBubble();
                        if (overlay.Buddy.Bubble == null || overlay.Buddy.Bubble.IsTranscript)
                        {
                            Console.Error.WriteLine("FAIL: BuddyAnimator.DismissTranscriptBubble wrongly cleared Say bubble");
                            return 61;
                        }
                        overlay.Buddy.ClearBubble();

                        overlay.Buddy.ShowTranscript("click here");
                        overlay.AddTargetPreview(new Point(240, 200));
                        if (overlay.MarkCount != 1 || overlay.Buddy.Bubble != null)
                        {
                            Console.Error.WriteLine("FAIL: OverlayForm.AddTargetPreview did not add TargetRing or dismiss transcript");
                            return 62;
                        }
                        overlay.StepFrame();
                        overlay.ClearMarks();

                        // Verify ClickRipple + DragTrail via OverlayForm.AddActionEffect
                        overlay.AddActionEffect("Click", new Point(220, 220), null);
                        overlay.AddActionEffect("Drag", new Point(220, 220), new Point(380, 260));
                        if (overlay.MarkCount != 2)
                        {
                            Console.Error.WriteLine("FAIL: OverlayForm.AddActionEffect did not add ClickRipple + DragTrail");
                            return 31;
                        }
                        overlay.StepFrame();
                        overlay.ClearMarks();

                        // Verify HandsFreeVoiceMonitor construction/disposal & suppression API
                        using (var hfMon = new HandsFreeVoiceMonitor { Sensitivity = 7 })
                        {
                            hfMon.Suppressed = true;
                            hfMon.SuppressForMs(250);
                            if (hfMon.IsRunning || hfMon.Sensitivity != 7)
                            {
                                Console.Error.WriteLine("FAIL: HandsFreeVoiceMonitor state invalid");
                                return 32;
                            }
                        }

                        // Verify MacroStore.DefaultMacros & MacroStore.Match (app-scoped + universal)
                        var defMacros = MacroStore.DefaultMacros();
                        if (defMacros == null || defMacros.Count < 3)
                        {
                            Console.Error.WriteLine("FAIL: MacroStore.DefaultMacros returned fewer than 3 defaults");
                            return 33;
                        }
                        var mResolve = MacroStore.Match(defMacros, "Clean up timeline!", "Resolve");
                        var mWrongApp = MacroStore.Match(defMacros, "clean up timeline", "notepad");
                        var mUniversal = MacroStore.Match(defMacros, "explain and find bugs", "Code");
                        if (mResolve == null || mResolve.Mode != "drive" || mWrongApp != null || mUniversal == null || mUniversal.Mode != "guide")
                        {
                            Console.Error.WriteLine("FAIL: MacroStore.Match app-scoping or universal match failed");
                            return 34;
                        }

                        // Verify expanded Pro-Editor VK table (f12, mute, volumeup, bracketleft, grave)
                        string[] vkKeys = new[] { "f12", "mute", "volumeup", "bracketleft", "grave" };
                        for (int k = 0; k < vkKeys.Length; k++)
                        {
                            ushort vkCode;
                            if (!InputExecutor.TryResolveVk(vkKeys[k], out vkCode) || vkCode == 0)
                            {
                                Console.Error.WriteLine("FAIL: InputExecutor.TryResolveVk failed for " + vkKeys[k]);
                                return 35;
                            }
                        }

                        // Verify PlanTypingSteps exact character ordering (CRLF, LF, TAB, Shift symbols, CapsLock, Unicode fallback)
                        var plan = InputExecutor.PlanTypingSteps("Hi!\r\nLine\t\u2713", IntPtr.Zero, false);
                        if (plan.Count != 10 ||
                            plan[0].IsUnicode || plan[0].Vk != (ushort)'H' || !plan[0].Shift ||
                            plan[1].IsUnicode || plan[1].Vk != (ushort)'I' || plan[1].Shift ||
                            plan[2].IsUnicode || !plan[2].Shift ||
                            plan[3].IsUnicode || plan[3].Vk != (ushort)Win32.VK_RETURN ||
                            plan[4].IsUnicode || plan[4].Vk != (ushort)'L' || !plan[4].Shift ||
                            plan[8].IsUnicode || plan[8].Vk != (ushort)Win32.VK_TAB ||
                            !plan[9].IsUnicode || plan[9].UnicodeText != "\u2713")
                        {
                            Console.Error.WriteLine("FAIL: InputExecutor.PlanTypingSteps ordering or key mapping invalid");
                            return 41;
                        }
                        var capsPlan = InputExecutor.PlanTypingSteps("aA", IntPtr.Zero, true);
                        if (capsPlan.Count != 2 || !capsPlan[0].Shift || capsPlan[1].Shift)
                        {
                            Console.Error.WriteLine("FAIL: InputExecutor.PlanTypingSteps CapsLock compensation invalid");
                            return 42;
                        }

                        // Verify ComputeAbsoluteVirtualCoords across negative multi-monitor virtual desktop bounds
                        var negVirt = new Rectangle(-1920, -1080, 3840, 2160);
                        int[] testXs = new[] { -1920, -1919, -960, -1, 0, 1, 1919 };
                        int[] testYs = new[] { -1080, -1079, 0, 1079 };
                        for (int xi = 0; xi < testXs.Length; xi++)
                        {
                            for (int yi = 0; yi < testYs.Length; yi++)
                            {
                                int nx, ny;
                                InputExecutor.ComputeAbsoluteVirtualCoords(testXs[xi], testYs[yi], negVirt, out nx, out ny);
                                int rx = negVirt.Left + (int)(((long)nx * negVirt.Width) / 65536L);
                                int ry = negVirt.Top + (int)(((long)ny * negVirt.Height) / 65536L);
                                if (rx != testXs[xi] || ry != testYs[yi])
                                {
                                    Console.Error.WriteLine(
                                        "FAIL: ComputeAbsoluteVirtualCoords mismatch at (" + testXs[xi] + "," + testYs[yi] +
                                        ") -> (" + rx + "," + ry + ")"
                                    );
                                    return 43;
                                }
                            }
                        }

                        if (!GuideWalkthrough.SelfTest())
                        {
                            Console.Error.WriteLine("FAIL: GuideWalkthrough step-by-step self-test failed");
                            return 14;
                        }

                        // Verify DropIconFactory, SaveIcoFile, SoundCues, DescribeActiveCaptureTarget, DisclosureHelper, HistoryStore, and all dialogs
                        using (var idleIco = DropIconFactory.CreateIcon(false))
                        using (var actIco = DropIconFactory.CreateIcon(true))
                        {
                            if (idleIco == null || actIco == null || idleIco.Width != 32 || actIco.Height != 32)
                            {
                                Console.Error.WriteLine("FAIL: DropIconFactory returned invalid icon");
                                return 15;
                            }
                        }

                        string tmpIco = Path.Combine(Path.GetTempPath(), "freefall-selftest-" + Guid.NewGuid().ToString("N") + ".ico");
                        try
                        {
                            if (!DropIconFactory.SaveIcoFile(tmpIco) || !File.Exists(tmpIco))
                            {
                                Console.Error.WriteLine("FAIL: DropIconFactory.SaveIcoFile failed");
                                return 19;
                            }
                            byte[] icoBytes = File.ReadAllBytes(tmpIco);
                            if (icoBytes.Length < 30 || icoBytes[0] != 0 || icoBytes[1] != 0 || icoBytes[2] != 1 || icoBytes[3] != 0 || icoBytes[6] != 32 || icoBytes[7] != 32)
                            {
                                Console.Error.WriteLine("FAIL: DropIconFactory.SaveIcoFile wrote invalid ICO header");
                                return 19;
                            }
                        }
                        finally
                        {
                            try { if (File.Exists(tmpIco)) File.Delete(tmpIco); } catch { }
                        }

                        using (var cues = new SoundCues(false))
                        {
                            if (cues.Enabled)
                            {
                                Console.Error.WriteLine("FAIL: SoundCues initial disabled state invalid");
                                return 20;
                            }
                            cues.PlayListenStart();
                            cues.PlayListenStop();
                            cues.PlayStep();
                            cues.PlayDone();
                            cues.PlayError();
                            cues.Enabled = true;
                            if (!cues.Enabled)
                            {
                                Console.Error.WriteLine("FAIL: SoundCues enable toggle failed");
                                return 20;
                            }
                        }

                        string autoTarget = capturer.DescribeActiveCaptureTarget(0);
                        string fixedTarget = capturer.DescribeActiveCaptureTarget(displays[0].Id);
                        if (string.IsNullOrWhiteSpace(autoTarget) || !autoTarget.StartsWith("Auto", StringComparison.Ordinal) ||
                            string.IsNullOrWhiteSpace(fixedTarget) || !fixedTarget.StartsWith("Monitor ", StringComparison.Ordinal))
                        {
                            Console.Error.WriteLine("FAIL: ScreenCapturer.DescribeActiveCaptureTarget invalid (" + autoTarget + " / " + fixedTarget + ")");
                            return 21;
                        }

                        var testSettings = new AppSettings { Provider = "openrouter:google/gemini-2.5-flash", CaptureMode = "app", PrivateApp = "notepad" };
                        var testRecs = DisclosureHelper.ResolveRecipients(testSettings, null, false);
                        string ind = DisclosureHelper.IndicatorText(testSettings.CaptureMode, testSettings.PrivateApp, testRecs, true);
                        string mbTitle = DisclosureHelper.MenuBarTitle(testSettings.CaptureMode, testSettings.PrivateApp, testRecs, true);
                        if (testRecs.Count != 1 || testRecs[0] != "OpenRouter (Google model)" || !ind.Contains("notepad") || !mbTitle.Contains("notepad"))
                        {
                            Console.Error.WriteLine("FAIL: DisclosureHelper routing or Private mode formatting failed");
                            return 16;
                        }

                        var memHistory = new List<HistoryEntry>();
                        var hEntry = HistoryStore.UpsertTask(memHistory, "self-test-sess", "1", "Self test task", "active", "dry-run", null);
                        HistoryStore.RecordStep(memHistory, "self-test-sess", new StepClockEntry { CmdId = "c1", Line = "click 10 20", Text = "Clicked", Ok = true, Status = "done" });
                        HistoryStore.ApplyClock(memHistory, "self-test-sess", "c1", 10, 20, 30, 40, 50, 60);
                        if (hEntry == null || hEntry.Steps.Count != 1 || Math.Abs(hEntry.Steps[0].TotalMs - 210.0) > 0.1)
                        {
                            Console.Error.WriteLine("FAIL: HistoryStore 6-clock accumulation failed");
                            return 17;
                        }

                        using (var testSettingsDlg = new SettingsDialog(testSettings, new Dictionary<string, string>(), null))
                        using (var testSettingsModels = new SettingsDialog(testSettings, new Dictionary<string, string>(), null, 1, "Ready"))
                        using (var testConfirmDlg = new ConfirmDialog(new ConfirmPromptEvent { ConfirmId = "t1", Summary = "Send email?", CountdownSec = 5 }, 5, new Point(400, 300)))
                        using (var testConsentDlg = new ShareConsentDialog(testSettings, testRecs, testRecs))
                        using (var testHistoryDlg = new HistoryDialog(memHistory, hEntry.Id))
                        using (var testOnboardDlg = new OnboardingDialog(testSettings, testRecs))
                        {
                            if (testSettingsDlg.Width <= 0 || testSettingsModels.Width <= 0 ||
                                testConfirmDlg.Width <= 0 || testConfirmDlg.Height != 38 || testConfirmDlg.ElapsedWaitSeconds < 0.0 ||
                                testConsentDlg.Width <= 0 || testHistoryDlg.Width <= 0 || testOnboardDlg.Width <= 0 ||
                                testSettingsDlg.FormBorderStyle != FormBorderStyle.None ||
                                testHistoryDlg.FormBorderStyle != FormBorderStyle.None)
                            {
                                Console.Error.WriteLine("FAIL: Dialog construction invalid size or chrome");
                                return 18;
                            }
                        }

                        // Verify Dual Light & Dark Theme Palette + Light mode MainForm & SettingsDialog construction
                        FreefallTheme.ApplyTheme("light");
                        if (!FreefallTheme.IsLight ||
                            FreefallTheme.Surface.ToArgb() != Color.FromArgb(255, 0xF6, 0xF7, 0xFA).ToArgb() ||
                            FreefallTheme.Ink.ToArgb() != Color.FromArgb(255, 0x16, 0x18, 0x1F).ToArgb() ||
                            FreefallTheme.CanopySoft.ToArgb() != Color.FromArgb(255, 0xFF, 0xE8, 0xDF).ToArgb())
                        {
                            Console.Error.WriteLine("FAIL: FreefallTheme.ApplyTheme(\"light\") tokens invalid");
                            return 25;
                        }
                        // Verify default Auto mode + AppSettings.FollowUpListenSec + ProtocolClient Pause/Resume & AutoMode wiring
                        var freshDefaults = new AppSettings();
                        if (!string.Equals(freshDefaults.Mode, "auto", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: AppSettings default Mode is not 'auto' (got '" + freshDefaults.Mode + "')");
                            return 36;
                        }
                        if (freshDefaults.FollowUpListenSec != 0 ||
                            !string.Equals(freshDefaults.BrainSttSpec, "whisper:base.en", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: AppSettings Wave 8 defaults invalid (FollowUpListenSec=" + freshDefaults.FollowUpListenSec + ", BrainSttSpec=" + freshDefaults.BrainSttSpec + ")");
                            return 63;
                        }
                        freshDefaults.FollowUpListenSec = 4;
                        if (freshDefaults.FollowUpListenSec != 4)
                        {
                            Console.Error.WriteLine("FAIL: AppSettings.FollowUpListenSec assignment failed");
                            return 64;
                        }
                        using (var protoCheck = new ProtocolClient(capturer, exec, overlay))
                        {
                            protoCheck.SetMode("auto");
                            if (!protoCheck.AutoMode || protoCheck.CurrentMode != "guide" || protoCheck.ActiveTurnMode != null || !capturer.HighDetailMode)
                            {
                                Console.Error.WriteLine("FAIL: ProtocolClient AutoMode wiring invalid on SetMode(\"auto\")");
                                return 37;
                            }
                            protoCheck.SetMode("drive");
                            if (protoCheck.AutoMode || protoCheck.CurrentMode != "drive" || capturer.HighDetailMode)
                            {
                                Console.Error.WriteLine("FAIL: ProtocolClient AutoMode wiring invalid on SetMode(\"drive\")");
                                return 38;
                            }
                            protoCheck.SetMode("auto");
                            if (!protoCheck.AutoMode || !capturer.HighDetailMode)
                            {
                                Console.Error.WriteLine("FAIL: ProtocolClient AutoMode restore invalid");
                                return 39;
                            }
                            if (protoCheck.IsPaused)
                            {
                                Console.Error.WriteLine("FAIL: ProtocolClient initial IsPaused should be false");
                                return 65;
                            }
                            protoCheck.PauseExecution();
                            if (!protoCheck.IsPaused)
                            {
                                Console.Error.WriteLine("FAIL: ProtocolClient.PauseExecution did not set IsPaused");
                                return 66;
                            }
                            protoCheck.ResumeExecution();
                            if (protoCheck.IsPaused)
                            {
                                Console.Error.WriteLine("FAIL: ProtocolClient.ResumeExecution did not clear IsPaused");
                                return 67;
                            }
                        }

                        var lightSettings = new AppSettings
                        {
                            Provider = "chatgpt:",
                            Mode = "auto",
                            ThemeMode = "light",
                            AcrylicBackdrop = true,
                            PointerLane = "dexter"
                        };
                        using (var lightMain = new MainForm(lightSettings))
                        using (var lightSettingsDlg = new SettingsDialog(lightSettings, new Dictionary<string, string>(), null, 0, "Ready"))
                        using (var lightModelsDlg = new SettingsDialog(lightSettings, new Dictionary<string, string>(), null, 1, "Ready"))
                        using (var lightVoiceDlg = new SettingsDialog(lightSettings, new Dictionary<string, string>(), null, 2, "Ready"))
                        {
                            string lightSegDetail;
                            if (!FreefallTheme.IsLight || lightMain.Width != 380 || lightMain.Height <= 0 ||
                                lightMain.BackColor.ToArgb() != FreefallTheme.Surface.ToArgb() ||
                                !lightMain.VerifyModeSegments(out lightSegDetail) ||
                                lightSettingsDlg.Width <= 0 || lightModelsDlg.Width <= 0 || lightVoiceDlg.Width <= 0)
                            {
                                Console.Error.WriteLine("FAIL: Light theme MainForm or SettingsDialog invalid");
                                return 26;
                            }
                        }

                        // Verify "system" mode tracks Win32.IsWindowsLightTheme(), then switch back to "dark"
                        FreefallTheme.ApplyTheme("system");
                        if (FreefallTheme.IsLight != Win32.IsWindowsLightTheme())
                        {
                            Console.Error.WriteLine("FAIL: FreefallTheme.ApplyTheme(\"system\") did not match Win32.IsWindowsLightTheme()");
                            return 27;
                        }

                        FreefallTheme.ApplyTheme("dark");
                        if (FreefallTheme.IsLight ||
                            FreefallTheme.Surface.ToArgb() != Color.FromArgb(255, 0x1D, 0x1F, 0x26).ToArgb() ||
                            FreefallTheme.Ink.ToArgb() != Color.FromArgb(255, 0xF2, 0xF4, 0xF8).ToArgb())
                        {
                            Console.Error.WriteLine("FAIL: FreefallTheme.ApplyTheme(\"dark\") tokens invalid");
                            return 28;
                        }

                        // Verify redesigned 380px MainForm constructs cleanly in Dark mode and live-switches theme
                        var darkSettings = new AppSettings { Provider = "chatgpt:", Mode = "auto", ThemeMode = "dark", AcrylicBackdrop = true };
                        using (var testMain = new MainForm(darkSettings))
                        {
                            string darkSegDetail;
                            if (testMain.Width != 380 || testMain.Height <= 0 || FreefallTheme.IsLight)
                            {
                                Console.Error.WriteLine("FAIL: MainForm invalid size (" + testMain.Width + "x" + testMain.Height + ")");
                                return 13;
                            }
                            if (!testMain.VerifyModeSegments(out darkSegDetail))
                            {
                                Console.Error.WriteLine("FAIL: MainForm 5-segment Auto mode bar check failed: " + darkSegDetail);
                                return 40;
                            }
                            string monPillDetail;
                            if (!testMain.VerifyMonitorPillLayout(out monPillDetail))
                            {
                                Console.Error.WriteLine("FAIL: MainForm monitor pill layout failed (dark): " + monPillDetail);
                                return 70;
                            }
                            darkSettings.ThemeMode = "light";
                            testMain.ApplyThemeToUi();
                            if (!FreefallTheme.IsLight || testMain.BackColor.ToArgb() != FreefallTheme.Surface.ToArgb())
                            {
                                Console.Error.WriteLine("FAIL: MainForm live theme switch to light failed");
                                return 29;
                            }
                            if (!testMain.VerifyMonitorPillLayout(out monPillDetail))
                            {
                                Console.Error.WriteLine("FAIL: MainForm monitor pill layout failed (light): " + monPillDetail);
                                return 71;
                            }
                            darkSettings.ThemeMode = "dark";
                            testMain.ApplyThemeToUi();
                            if (FreefallTheme.IsLight || testMain.BackColor.ToArgb() != FreefallTheme.Surface.ToArgb())
                            {
                                Console.Error.WriteLine("FAIL: MainForm live theme switch back to dark failed");
                                return 30;
                            }
                        }

                        // Verify Wave 9 multi-monitor APIs: ListDisplaysWithApps, All-Monitors capture & negative-X mapping,
                        // SuggestDisplayForPrompt, switch_display in Guide mode, MonitorPickerDialog & Settings General tab
                        var displaysWithApps = Win32.ListDisplaysWithApps();
                        if (displaysWithApps == null || displaysWithApps.Count == 0)
                        {
                            Console.Error.WriteLine("FAIL: Win32.ListDisplaysWithApps() returned empty");
                            return 72;
                        }
                        for (int di = 0; di < displaysWithApps.Count; di++)
                        {
                            var ds = displaysWithApps[di];
                            if (ds == null || ds.Id <= 0 || ds.Width <= 0 || ds.Height <= 0 || ds.Apps == null)
                            {
                                Console.Error.WriteLine("FAIL: Win32.ListDisplaysWithApps() entry invalid at index " + di);
                                return 73;
                            }
                        }

                        var combinedFrame = capturer.CaptureIfChanged(-1, 1.0, true);
                        Rectangle vBounds = Win32.VirtualScreenBounds();
                        if (combinedFrame == null || combinedFrame.JpegBytes == null || combinedFrame.JpegBytes.Length < 100 ||
                            capturer.ActiveCapturedDisplayId != -1 || combinedFrame.SourceRect != vBounds)
                        {
                            Console.Error.WriteLine("FAIL: ScreenCapturer.CaptureIfChanged(-1, ...) All-Monitors capture invalid");
                            return 74;
                        }
                        if (vBounds.Left < 0)
                        {
                            Point mappedLeft = capturer.FrameToScreen(combinedFrame.Seq, combinedFrame.Width * 0.1, combinedFrame.Height * 0.5);
                            if (mappedLeft.X >= 0)
                            {
                                Console.Error.WriteLine("FAIL: All-Monitors FrameToScreen did not map negative-X monitor (got X=" + mappedLeft.X + ")");
                                return 75;
                            }
                        }

                        string suggestReason;
                        if (displaysWithApps.Count > 1)
                        {
                            int bothSug = capturer.SuggestDisplayForPrompt("look at both monitors", null, out suggestReason);
                            if (bothSug != -1)
                            {
                                Console.Error.WriteLine("FAIL: SuggestDisplayForPrompt('look at both monitors') returned " + bothSug);
                                return 76;
                            }
                            DisplayAppSummary leftMost = displaysWithApps[0];
                            DisplayAppSummary rightMost = displaysWithApps[0];
                            for (int di = 1; di < displaysWithApps.Count; di++)
                            {
                                if (displaysWithApps[di].X < leftMost.X) leftMost = displaysWithApps[di];
                                if (displaysWithApps[di].X > rightMost.X) rightMost = displaysWithApps[di];
                            }
                            int leftSug = capturer.SuggestDisplayForPrompt("check my left monitor", null, out suggestReason);
                            int rightSug = capturer.SuggestDisplayForPrompt("check my right monitor", null, out suggestReason);
                            if (leftSug != leftMost.Id || rightSug != rightMost.Id)
                            {
                                Console.Error.WriteLine("FAIL: SuggestDisplayForPrompt left/right mismatch (" + leftSug + "/" + rightSug + ")");
                                return 77;
                            }
                        }

                        var switchedIds = new List<int>();
                        exec.DisplaySwitched += delegate(int switchedId) { switchedIds.Add(switchedId); };
                        var swAll = exec.Execute("switch_display 0", "guide", combinedFrame.Seq, false);
                        var swOne = exec.Execute("switch_display " + displaysWithApps[0].Id, "guide", combinedFrame.Seq, false);
                        var swBadNeg = exec.Execute("switch_display -1", "guide", combinedFrame.Seq, false);
                        var swBadTxt = exec.Execute("switch_display abc", "guide", combinedFrame.Seq, false);
                        capturer.PinDisplayForNextFrames(0, 0);
                        if (!swAll.Ok || !swOne.Ok || swBadNeg.Ok || swBadTxt.Ok ||
                            switchedIds.Count < 2 || switchedIds[0] != -1 || switchedIds[1] != displaysWithApps[0].Id)
                        {
                            Console.Error.WriteLine("FAIL: switch_display Guide execution or DisplaySwitched event invalid");
                            return 78;
                        }

                        // Verify Wave B: WaveformMeter, CommandPaletteDialog (filter + Dark/Light), MiniHudForm (Dark/Light), and TryStripWakeWord
                        double[] sampleBands = new[] { 0.20, 0.55, 0.90, 0.75, 0.45, 0.65, 0.85, 0.30 };
                        string strippedWake;
                        if (!VoiceEngine.TryStripWakeWord("Hey Updraft open Excel", "updraft", out strippedWake) ||
                            !string.Equals(strippedWake, "open Excel", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.TryStripWakeWord failed on 'Hey Updraft open Excel'");
                            return 44;
                        }
                        if (!VoiceEngine.TryStripWakeWord("Updraft, split clip", "updraft", out strippedWake) ||
                            !string.Equals(strippedWake, "split clip", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.TryStripWakeWord failed on 'Updraft, split clip'");
                            return 44;
                        }
                        if (!VoiceEngine.TryStripWakeWord("Hey Freefall open Excel", "updraft", out strippedWake) ||
                            !string.Equals(strippedWake, "open Excel", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.TryStripWakeWord failed on 'Hey Freefall open Excel' with updraft wake setting");
                            return 44;
                        }
                        if (!VoiceEngine.TryStripWakeWord("Hey Freefall open Excel", "freefall", out strippedWake) ||
                            !string.Equals(strippedWake, "open Excel", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.TryStripWakeWord failed on 'Hey Freefall open Excel'");
                            return 44;
                        }
                        if (VoiceEngine.TryStripWakeWord("open Excel without wake word", "updraft", out strippedWake) ||
                            VoiceEngine.TryStripWakeWord("open Excel without wake word", "freefall", out strippedWake))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.TryStripWakeWord matched non-wake utterance");
                            return 45;
                        }
                        if (!VoiceEngine.TryStripWakeWord("Freefall, split clip", "freefall", out strippedWake) ||
                            !string.Equals(strippedWake, "split clip", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.TryStripWakeWord failed on 'Freefall, split clip'");
                            return 46;
                        }

                        string[] checkThemes = new[] { "dark", "light" };
                        for (int ti = 0; ti < checkThemes.Length; ti++)
                        {
                            FreefallTheme.ApplyTheme(checkThemes[ti]);
                            using (var wf = new WaveformMeter(12))
                            using (var wfBmp = new Bitmap(352, 22))
                            {
                                wf.Active = true;
                                wf.SetBands(sampleBands);
                                wf.DrawToBitmap(wfBmp, new Rectangle(0, 0, wf.Width, wf.Height));
                                wf.Reset();
                                if (wf.BarCount != 12)
                                {
                                    Console.Error.WriteLine("FAIL: WaveformMeter bar count invalid");
                                    return 47;
                                }
                            }

                            var openSample = new List<string> { "EXCEL", "Resolve", "Code" };
                            using (var pal = new CommandPaletteDialog("EXCEL", openSample, defMacros, darkSettings))
                            using (var palBmp = new Bitmap(pal.Width, pal.Height))
                            {
                                if (pal.Width != 420 || pal.Height != 340 || pal.FormBorderStyle != FormBorderStyle.None || pal.FilteredCount < 10)
                                {
                                    Console.Error.WriteLine("FAIL: CommandPaletteDialog geometry or initial items invalid (" + checkThemes[ti] + ")");
                                    return 48;
                                }
                                var initialItems = pal.GetFilteredItems();
                                if (initialItems.Count == 0 || !string.Equals(initialItems[0].Category, "Excel", StringComparison.OrdinalIgnoreCase))
                                {
                                    Console.Error.WriteLine("FAIL: CommandPaletteDialog did not prioritize active app (Excel) at top");
                                    return 49;
                                }
                                pal.SetFilterQuery("davinci");
                                if (pal.FilteredCount < 4)
                                {
                                    Console.Error.WriteLine("FAIL: CommandPaletteDialog 'davinci' filter returned too few items: " + pal.FilteredCount);
                                    return 50;
                                }
                                pal.SetFilterQuery("budget");
                                if (pal.FilteredCount < 1)
                                {
                                    Console.Error.WriteLine("FAIL: CommandPaletteDialog 'budget' filter failed");
                                    return 51;
                                }
                                pal.SetFilterQuery("zzzz_no_such_command");
                                if (pal.FilteredCount != 0)
                                {
                                    Console.Error.WriteLine("FAIL: CommandPaletteDialog empty filter did not yield 0");
                                    return 52;
                                }
                                pal.SetFilterQuery("");
                                pal.DrawToBitmap(palBmp, new Rectangle(0, 0, pal.Width, pal.Height));
                            }

                            using (var hud = new MiniHudForm(false))
                            using (var hudBmp = new Bitmap(hud.Width, hud.Height))
                            {
                                IntPtr hudHandle = hud.Handle;
                                Rectangle hudWork = Screen.FromControl(hud).WorkingArea;
                                if (hudHandle == IntPtr.Zero || hud.Width != 184 || hud.Height != 36 ||
                                    hud.FormBorderStyle != FormBorderStyle.None ||
                                    hud.Region == null || Math.Abs(hud.Opacity - 1.0) > 0.001 ||
                                    hud.Bottom > hudWork.Bottom)
                                {
                                    Console.Error.WriteLine(
                                        "FAIL: MiniHudForm geometry/DWM/taskbar clearance invalid (" + checkThemes[ti] +
                                        ", opacity=" + hud.Opacity + ", bottom=" + hud.Bottom + ", workBottom=" + hudWork.Bottom + ")"
                                    );
                                    return 53;
                                }
                                hud.SetStatus("Listening", FreefallTheme.Canopy, true, false);
                                hud.SetBands(sampleBands);
                                hud.ApplyTheme(true);
                                hud.DrawToBitmap(hudBmp, new Rectangle(0, 0, hud.Width, hud.Height));
                            }

                            using (var penDock = new EpicPenDock(overlay))
                            using (var expCard = new ExplanationCard())
                            {
                                IntPtr dockHandle = penDock.Handle;
                                IntPtr cardHandle = expCard.Handle;
                                expCard.ShowAnswer("Found the issue: .directory-toolbar uses display: flex (home.css:582) without flex-wrap.", new Point(120, 120), true);
                                int collapsedH = expCard.Height;
                                expCard.SetClarifyExpanded(true);
                                expCard.SetClarifyBusy(true);
                                var cardCtx = expCard.GetActiveStepContext(true);
                                Rectangle dockWork = Screen.FromControl(penDock).WorkingArea;
                                Rectangle cardWork = Screen.FromControl(expCard).WorkingArea;
                                if (dockHandle == IntPtr.Zero || cardHandle == IntPtr.Zero ||
                                    penDock.Bottom > dockWork.Bottom || expCard.Bottom > cardWork.Bottom ||
                                    !expCard.IsFixButtonVisible ||
                                    !expCard.IsClarifyExpanded || !expCard.IsClarifyBusy || expCard.Height <= collapsedH ||
                                    cardCtx == null || !cardCtx.Active || cardCtx.Kind != "guide" || !cardCtx.Clarifying)
                                {
                                    Console.Error.WriteLine("FAIL: EpicPenDock or ExplanationCard taskbar clearance / Fix-it / clarify bar invalid (" + checkThemes[ti] + ")");
                                    return 81;
                                }
                                expCard.SetClarifyBusy(false);
                                expCard.SetClarifyExpanded(false);
                                if (expCard.IsClarifyExpanded || expCard.Height != collapsedH)
                                {
                                    Console.Error.WriteLine("FAIL: ExplanationCard clarify collapse did not restore height (" + checkThemes[ti] + ")");
                                    return 81;
                                }
                                expCard.ShowAnswer("All set.", new Point(120, 120), false);
                                if (expCard.IsFixButtonVisible)
                                {
                                    Console.Error.WriteLine("FAIL: ExplanationCard Fix-it should be hidden when showFixAction=false (" + checkThemes[ti] + ")");
                                    return 81;
                                }
                                expCard.Hide();
                            }

                            var voiceTabSettings = new AppSettings
                            {
                                Provider = "chatgpt:",
                                Mode = "auto",
                                ThemeMode = checkThemes[ti],
                                BrainSttSpec = ti == 0 ? "whisper:base.en" : "openai:gpt-4o-mini-transcribe",
                                FollowUpListenSec = 4,
                                VoiceEngine = ti == 0 ? "neural" : "elevenlabs",
                                NeuralVoiceId = NeuralTts.DefaultVoiceId,
                                ElevenLabsVoiceId = ElevenLabsTts.DefaultVoiceId,
                                ElevenLabsModelId = ElevenLabsTts.DefaultModelId
                            };
                            using (var voiceDlg = new SettingsDialog(voiceTabSettings, new Dictionary<string, string>(), null, 2, "Ready"))
                            using (var voiceBmp = new Bitmap(voiceDlg.Width, voiceDlg.Height))
                            using (var pauseBtn = new FreefallButton { Text = "Pause", Icon = FreefallIconGlyph.Pause, IconSize = 9, Size = new Size(68, 22) })
                            using (var pauseBmp = new Bitmap(68, 22))
                            {
                                string voiceDetail;
                                if (!voiceDlg.VerifyVoiceTab(out voiceDetail))
                                {
                                    Console.Error.WriteLine("FAIL: Settings Voice tab check failed (" + checkThemes[ti] + "): " + voiceDetail);
                                    return 68;
                                }
                                voiceDlg.DrawToBitmap(voiceBmp, new Rectangle(0, 0, voiceDlg.Width, voiceDlg.Height));
                                pauseBtn.DrawToBitmap(pauseBmp, new Rectangle(0, 0, pauseBtn.Width, pauseBtn.Height));
                            }

                            var genMultiSettings = new AppSettings
                            {
                                Provider = "chatgpt:",
                                Mode = "auto",
                                ThemeMode = checkThemes[ti],
                                CaptureDisplayId = -1,
                                AskMonitorBeforeCapture = (ti == 0)
                            };
                            using (var genDlg = new SettingsDialog(genMultiSettings, new Dictionary<string, string>(), null, 0, "Ready"))
                            using (var genBmp = new Bitmap(genDlg.Width, genDlg.Height))
                            {
                                string genDetail;
                                if (!genDlg.VerifyGeneralMultiMonTab(out genDetail))
                                {
                                    Console.Error.WriteLine("FAIL: Settings General multi-mon tab check failed (" + checkThemes[ti] + "): " + genDetail);
                                    return 79;
                                }
                                genDlg.DrawToBitmap(genBmp, new Rectangle(0, 0, genDlg.Width, genDlg.Height));
                            }

                            using (var picker = new MonitorPickerDialog(displaysWithApps, displaysWithApps[0].Id, null, false))
                            using (var pickerBmp = new Bitmap(picker.Width, picker.Height))
                            {
                                int expectedOpts = Math.Min(9, displaysWithApps.Count) + 1;
                                if (picker.FormBorderStyle != FormBorderStyle.None || picker.OptionCount != expectedOpts || !picker.Cancelled)
                                {
                                    Console.Error.WriteLine("FAIL: MonitorPickerDialog geometry or option count invalid (" + checkThemes[ti] + ")");
                                    return 80;
                                }
                                picker.DrawToBitmap(pickerBmp, new Rectangle(0, 0, picker.Width, picker.Height));
                            }
                        }
                        FreefallTheme.ApplyTheme("dark");

                        // Verify ElevenLabs TTS engine self-test + DPAPI secret round-trip + config defaults
                        string elSelfDetail;
                        if (!ElevenLabsTts.SelfTest(out elSelfDetail))
                        {
                            Console.Error.WriteLine("FAIL: ElevenLabsTts.SelfTest failed: " + elSelfDetail);
                            return 82;
                        }
                        string vpSelfErr;
                        if (!VoicePack.SelfTest(out vpSelfErr))
                        {
                            Console.Error.WriteLine("FAIL: VoicePack.SelfTest failed: " + vpSelfErr);
                            return 104;
                        }
                        string neuralSelfErr;
                        if (!NeuralTts.SelfTest(out neuralSelfErr))
                        {
                            Console.Error.WriteLine("FAIL: NeuralTts.SelfTest failed: " + neuralSelfErr);
                            return 105;
                        }
                        string encSecret = SecureConfig.ProtectSecret("sk_0123456789abcdef0123456789abcdef");
                        string decSecret = SecureConfig.UnprotectSecret(encSecret);
                        var elDefaults = new AppSettings();
                        if (string.IsNullOrEmpty(encSecret) ||
                            decSecret != "sk_0123456789abcdef0123456789abcdef" ||
                            !string.Equals(elDefaults.VoiceEngine, "neural", StringComparison.Ordinal) ||
                            !string.Equals(elDefaults.NeuralVoiceId, NeuralTts.DefaultVoiceId, StringComparison.Ordinal) ||
                            Math.Abs(elDefaults.BoardDrawSpeed - 1.0) > 0.001 ||
                            elDefaults.ElevenLabsVoiceId != ElevenLabsTts.DefaultVoiceId ||
                            elDefaults.ElevenLabsModelId != ElevenLabsTts.DefaultModelId)
                        {
                            Console.Error.WriteLine("FAIL: Neural/ElevenLabs DPAPI round-trip or AppSettings v0.3.0 defaults invalid");
                            return 83;
                        }
                        if (!MainForm.ShouldOfferFixAction("Found CSS overflow bug in home.css line 582") ||
                            MainForm.ShouldOfferFixAction("The capital of France is Paris."))
                        {
                            Console.Error.WriteLine("FAIL: MainForm.ShouldOfferFixAction heuristic check failed");
                            return 106;
                        }
                        using (var browserPal = new CommandPaletteDialog("chrome", new List<string> { "chrome" }, defMacros, darkSettings))
                        {
                            var bItems = browserPal.GetFilteredItems();
                            if (bItems.Count == 0 || !string.Equals(bItems[0].Category, "Browser", StringComparison.OrdinalIgnoreCase))
                            {
                                Console.Error.WriteLine("FAIL: CommandPaletteDialog did not prioritize Browser suggestions for Chrome");
                                return 107;
                            }
                        }

                        // Verify splash-screen filter and 5-Layer Universal Windows App Launcher
                        if (!Win32.IsSplashWindowClass("MsoSplash") || Win32.IsSplashWindowClass("OpusApp"))
                        {
                            Console.Error.WriteLine("FAIL: Win32.IsSplashWindowClass check failed");
                            return 54;
                        }
                        string notepadTarget = InputExecutor.ResolveLaunchTarget("Notepad");
                        if (string.IsNullOrEmpty(notepadTarget) ||
                            (!File.Exists(notepadTarget) &&
                             !notepadTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(notepadTarget, "notepad.exe", StringComparison.OrdinalIgnoreCase)))
                        {
                            Console.Error.WriteLine("FAIL: InputExecutor.ResolveLaunchTarget(\"Notepad\") invalid: " + notepadTarget);
                            return 55;
                        }
                        string settingsTarget = InputExecutor.ResolveLaunchTarget("Settings");
                        if (!string.Equals(settingsTarget, "ms-settings:", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine("FAIL: InputExecutor.ResolveLaunchTarget(\"Settings\") invalid: " + settingsTarget);
                            return 56;
                        }
                        string wordTarget = InputExecutor.ResolveLaunchTarget("Word");
                        string msWordTarget = InputExecutor.ResolveLaunchTarget("Microsoft Word");
                        string shortMsWordTarget = InputExecutor.ResolveLaunchTarget("MS Word");
                        string excelTarget = InputExecutor.ResolveLaunchTarget("Excel");
                        bool officeInstalled =
                            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft Office\root\Office16\WINWORD.EXE")) ||
                            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft Office\root\Office16\WINWORD.EXE")) ||
                            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Word.lnk"));
                        if (officeInstalled)
                        {
                            bool wordOk = !string.IsNullOrEmpty(wordTarget) &&
                                (File.Exists(wordTarget) || wordTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase));
                            bool excelOk = !string.IsNullOrEmpty(excelTarget) &&
                                (File.Exists(excelTarget) || excelTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase));
                            if (!wordOk || !excelOk ||
                                !string.Equals(wordTarget, msWordTarget, StringComparison.OrdinalIgnoreCase) ||
                                !string.Equals(wordTarget, shortMsWordTarget, StringComparison.OrdinalIgnoreCase))
                            {
                                Console.Error.WriteLine(
                                    "FAIL: Office launcher resolution invalid (Word='" + wordTarget +
                                    "', Microsoft Word='" + msWordTarget +
                                    "', MS Word='" + shortMsWordTarget +
                                    "', Excel='" + excelTarget + "')"
                                );
                                return 57;
                            }
                        }

                        // Verify Updraft Board (`WhiteboardForm`) + `wb_*` read-only commands across modes
                        var receivedWb = new List<WhiteboardCommand>();
                        Action<WhiteboardCommand> wbHandler = delegate(WhiteboardCommand c) { receivedWb.Add(c); };
                        exec.WhiteboardCommandReceived += wbHandler;
                        try
                        {
                            var wbOpenArgs = new Dictionary<string, object> { { "text", "Sample Population" } };
                            var wbEllipseArgs = new Dictionary<string, object>
                            {
                                { "x", 390 }, { "y", 335 }, { "rx", 250 }, { "ry", 175 }, { "color", "cyan" }, { "text", "150m Men" }
                            };
                            var wbArrowArgs = new Dictionary<string, object>
                            {
                                { "x1", 365 }, { "y1", 350 }, { "x2", 660 }, { "y2", 245 }, { "color", "green" }, { "curved", true }, { "text", "Sample" }
                            };
                            var wbPlotArgs = new Dictionary<string, object>
                            {
                                { "points", new object[] { new object[] { 100, 500 }, new object[] { 300, 320 }, new object[] { 550, 260 } } },
                                { "color", "pink" },
                                { "text", "f(x)" }
                            };
                            var rOpen = exec.Execute("wb_open \"Sample Population\"", "guide", frame.Seq, false, null, "wb_open", wbOpenArgs);
                            var rEllipse = exec.Execute("wb_ellipse 390 335 250 175 cyan \"150m Men\"", "guide", frame.Seq, false, null, "wb_ellipse", wbEllipseArgs);
                            var rArrow = exec.Execute("wb_arrow 365 350 660 245 green curved \"Sample\"", "drive", frame.Seq, false, null, "wb_arrow", wbArrowArgs);
                            var rPlot = exec.Execute("wb_plot 100,500 300,320 550,260 pink \"f(x)\"", "dry-run", frame.Seq, false, null, "wb_plot", wbPlotArgs);
                            var rClear = exec.Execute("wb_clear", "background", frame.Seq, false, null, "wb_clear", new Dictionary<string, object>());
                            var rClarify = exec.Execute("wb_clarify \"Why 256 - 248?\"", "guide", frame.Seq, false, null, "wb_clarify", new Dictionary<string, object> { { "text", "Why 256 - 248?" } });
                            if (!rOpen.Ok || !rEllipse.Ok || !rArrow.Ok || !rPlot.Ok || !rClear.Ok || !rClarify.Ok ||
                                receivedWb.Count != 6 || !receivedWb[2].Curved || receivedWb[3].Points.Count != 3 ||
                                receivedWb[5].Verb != "wb_clarify" || receivedWb[5].Text != "Why 256 - 248?")
                            {
                                Console.Error.WriteLine("FAIL: wb_* InputExecutor dispatch across modes invalid");
                                return 85;
                            }
                        }
                        finally
                        {
                            exec.WhiteboardCommandReceived -= wbHandler;
                        }

                        using (var wb = new WhiteboardForm())
                        {
                            wb.AutoSaveEnabled = false;
                            IntPtr wbHandle = wb.Handle;
                            wb.LoadSampleVisualLesson(true);
                            Rectangle wbWork = Screen.FromControl(wb).WorkingArea;
                            if (wbHandle == IntPtr.Zero || wb.FormBorderStyle != FormBorderStyle.None || wb.Region != null ||
                                wb.Bottom > wbWork.Bottom || wb.Right > wbWork.Right || wb.Left < wbWork.Left || wb.Top < wbWork.Top ||
                                wb.StepCount < 2 || !wb.IsDarkBoard || !wb.VisibleToAi)
                            {
                                Console.Error.WriteLine(
                                    "FAIL: WhiteboardForm geometry/WorkingArea/defaults invalid (bounds=" + wb.Bounds + ", work=" + wbWork + ", region=" + (wb.Region != null) + ")"
                                );
                                return 86;
                            }

                            // Verify Dark chalkboard offscreen render contains non-empty luminous chalk pixels
                            using (var darkBmp = wb.RenderCanvasToBitmap(800, 480))
                            {
                                int chalkPixels = 0;
                                Color darkBg = Color.FromArgb(255, 0x0B, 0x0D, 0x12);
                                for (int y = 0; y < darkBmp.Height; y += 2)
                                {
                                    for (int x = 0; x < darkBmp.Width; x += 2)
                                    {
                                        Color px = darkBmp.GetPixel(x, y);
                                        if (Math.Abs(px.R - darkBg.R) + Math.Abs(px.G - darkBg.G) + Math.Abs(px.B - darkBg.B) > 45)
                                        {
                                            chalkPixels++;
                                        }
                                    }
                                }
                                if (chalkPixels < 400)
                                {
                                    Console.Error.WriteLine("FAIL: WhiteboardForm Dark canvas render had too few chalk pixels (" + chalkPixels + ")");
                                    return 87;
                                }
                            }

                            // Verify Light whiteboard theme + step navigation
                            wb.SetDarkBoard(false);
                            wb.StepBack(false);
                            wb.StepNext(false);
                            using (var lightBmp = wb.RenderCanvasToBitmap(800, 480))
                            {
                                int inkPixels = 0;
                                Color lightBg = Color.FromArgb(255, 0xFA, 0xFA, 0xFB);
                                for (int y = 0; y < lightBmp.Height; y += 2)
                                {
                                    for (int x = 0; x < lightBmp.Width; x += 2)
                                    {
                                        Color px = lightBmp.GetPixel(x, y);
                                        if (Math.Abs(px.R - lightBg.R) + Math.Abs(px.G - lightBg.G) + Math.Abs(px.B - lightBg.B) > 45)
                                        {
                                            inkPixels++;
                                        }
                                    }
                                }
                                if (wb.IsDarkBoard || inkPixels < 400)
                                {
                                    Console.Error.WriteLine("FAIL: WhiteboardForm Light canvas render invalid (inkPixels=" + inkPixels + ")");
                                    return 88;
                                }
                            }
                            wb.SetDarkBoard(true);

                            // Replay EXACT 5-step 65.109.92.5/21 subnetting lesson (title before first say + mid-lesson wb_clear page flip)
                            var activatedSteps = new List<Tuple<int, string>>();
                            wb.StepActivated += delegate(int idx, string narr) { activatedSteps.Add(Tuple.Create(idx, narr)); };

                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_open", Text = "Subnetting 65.109.92.5/21" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 30, Text = "Subnetting 65.109.92.5/21", ColorName = "cyan", SizeName = "xl" });

                            bool s1Now, s2Now, s3Now, s4Now, s5Now;
                            wb.AddNarration("First, look at the /21 prefix: 21 network bits leave 11 host bits, splitting the 3rd octet into 5 network bits and 3 host bits.", out s1Now);
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 95, Text = "1) /21 = 11111111 . 11111111 . 11111|000 . 00000000", ColorName = "white", SizeName = "md" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 135, Text = "   Mask: 255.255.248.0   (3rd octet is the interesting octet)", ColorName = "green", SizeName = "md" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 172, Text = "   Host bits = 32 - 21 = 11  ->  2^11 - 2 = 2,046 usable hosts", ColorName = "yellow", SizeName = "sm" });

                            wb.AddNarration("The third octet has 3 host bits, so the subnet block size is 2^3 = 8.", out s2Now);
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 220, Text = "2) Block size in 3rd octet = 256 - 248 = 8  (2^3 = 8)", ColorName = "orange", SizeName = "md" });

                            wb.AddNarration("Count by eights on a number line to bracket 92 between 88 and 96.", out s3Now);
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_line", X1 = 80, Y1 = 315, X2 = 900, Y2 = 315, ColorName = "cyan" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 90, Y = 328, Text = "0   ...   80        88        92        96        104", ColorName = "white", SizeName = "md" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_arrow", X1 = 475, Y1 = 262, X2 = 475, Y2 = 308, ColorName = "yellow", Curved = false, Text = "92 falls in [88..95]" });

                            wb.AddNarration("Set the 4th octet to 0 for Network (65.109.88.0), and one below the next subnet (65.109.96.0) for Broadcast (65.109.95.255).", out s4Now);
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 405, Text = "4) Network: 65.109.88.0   |   Next subnet: 65.109.96.0", ColorName = "green", SizeName = "md" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 445, Text = "   Broadcast: 65.109.95.255", ColorName = "pink", SizeName = "md" });

                            wb.AddNarration("Finally, add one to the network address and subtract one from broadcast for the usable host range.", out s5Now);
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_clear" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 60, Y = 34, Text = "Final Answers — 65.109.92.5/21", ColorName = "cyan", SizeName = "xl" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_box", X = 80, Y = 110, W = 820, H = 370, ColorName = "yellow", Text = "" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 120, Y = 148, Text = "Subnet Mask:     255.255.248.0 (/21)", ColorName = "white", SizeName = "lg" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 120, Y = 212, Text = "Network Address: 65.109.88.0", ColorName = "green", SizeName = "lg" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 120, Y = 276, Text = "Usable Hosts:    65.109.88.1  –  65.109.95.254", ColorName = "yellow", SizeName = "lg" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 120, Y = 340, Text = "Broadcast:       65.109.95.255", ColorName = "pink", SizeName = "lg" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 120, Y = 404, Text = "Next Subnet:     65.109.96.0  (2,046 hosts)", ColorName = "cyan", SizeName = "md" });

                            if (!s1Now || s2Now || s3Now || s4Now || s5Now ||
                                wb.StepCount != 5 || wb.CurrentStepIndex != 0 ||
                                wb.CurrentPageStartStepIndex != 0 ||
                                wb.NarrationHeaderText != "UPDRAFT TUTOR \u00B7 STEP 1 OF 5" ||
                                !wb.NarrationBodyText.StartsWith("First, look at the /21", StringComparison.Ordinal) ||
                                wb.NextButtonText != "Next \u25B6" ||
                                wb.NarrationHeaderText.IndexOf("KHAN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                wb.Text.IndexOf("KHAN", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                Console.Error.WriteLine(
                                    "FAIL: Whiteboard 5-step subnetting pacing check failed (steps=" + wb.StepCount +
                                    ", cur=" + wb.CurrentStepIndex + ", hdr='" + wb.NarrationHeaderText +
                                    "', body='" + wb.NarrationBodyText + "', next='" + wb.NextButtonText + "')"
                                );
                                return 95;
                            }

                            // Advance Steps 1 -> 2 -> 3 -> 4 -> 5 and verify Page 1 cumulative + Page 2 fresh flip
                            wb.StepNext(true); // Step 2 (idx 1)
                            wb.StepNext(true); // Step 3 (idx 2, Number Line)
                            int step3VisibleStrokes = wb.GetVisibleStrokeCount(2);
                            if (wb.CurrentStepIndex != 2 || wb.CurrentPageStartStepIndex != 0 ||
                                wb.NarrationHeaderText != "UPDRAFT TUTOR \u00B7 STEP 3 OF 5" ||
                                !wb.NarrationBodyText.StartsWith("Count by eights", StringComparison.Ordinal) ||
                                step3VisibleStrokes != 8)
                            {
                                Console.Error.WriteLine("FAIL: Whiteboard Step 3/5 number-line cumulative state invalid (strokes=" + step3VisibleStrokes + ")");
                                return 96;
                            }
                            wb.StepNext(true); // Step 4 (idx 3)
                            int step4VisibleStrokes = wb.GetVisibleStrokeCount(3);
                            wb.StepNext(true); // Step 5 (idx 4, fresh page after wb_clear)
                            int step5VisibleStrokes = wb.GetVisibleStrokeCount(4);
                            if (wb.CurrentStepIndex != 4 || wb.CurrentPageStartStepIndex != 4 ||
                                wb.NarrationHeaderText != "UPDRAFT TUTOR \u00B7 STEP 5 OF 5" ||
                                !wb.NarrationBodyText.StartsWith("Finally, add one", StringComparison.Ordinal) ||
                                wb.NextButtonText != "Done \u2713" ||
                                step5VisibleStrokes != 7 ||
                                activatedSteps.Count != 4)
                            {
                                Console.Error.WriteLine(
                                    "FAIL: Whiteboard Step 5/5 wb_clear fresh-page flip invalid (cur=" + wb.CurrentStepIndex +
                                    ", pageStart=" + wb.CurrentPageStartStepIndex + ", strokes=" + step5VisibleStrokes +
                                    ", next='" + wb.NextButtonText + "', events=" + activatedSteps.Count + ")"
                                );
                                return 97;
                            }

                            // Step Back from Step 5 -> Step 4 must restore Page 1 (number line + binary breakdown)!
                            wb.StepBack(true);
                            if (wb.CurrentStepIndex != 3 || wb.CurrentPageStartStepIndex != 0 ||
                                wb.GetVisibleStrokeCount(wb.CurrentStepIndex) != step4VisibleStrokes ||
                                wb.NextButtonText != "Next \u25B6" ||
                                !wb.NarrationBodyText.StartsWith("Set the 4th octet", StringComparison.Ordinal))
                            {
                                Console.Error.WriteLine("FAIL: Whiteboard Back from Page 2 -> Step 4 did not restore Page 1");
                                return 98;
                            }

                            // Non-destructive Mid-Lesson Step 2 Clarification Flow:
                            // Jump back to Step 2 (index 1), expand Clarify bar, arm clarification, insert wb_clarify + say + wb_text,
                            // and verify Steps 3, 4, 5 are 100% preserved!
                            wb.StepBack(false); // Step 3 (idx 2)
                            wb.StepBack(false); // Step 2 (idx 1)
                            wb.SetClarifyBarVisible(true, false);
                            var step2Ctx = wb.GetActiveStepContext(true);
                            if (wb.CurrentStepIndex != 1 || !wb.IsClarifyBarVisible ||
                                step2Ctx == null || !step2Ctx.Active || step2Ctx.Kind != "board" ||
                                step2Ctx.StepIndex != 2 || step2Ctx.StepTotal != 5 || !step2Ctx.Clarifying ||
                                step2Ctx.StepDrawings.Count == 0)
                            {
                                Console.Error.WriteLine("FAIL: Whiteboard Step 2 clarify bar / BoardStepContext invalid");
                                return 99;
                            }

                            wb.ArmClarificationInsert();
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_clarify", Text = "Why 256 - 248?" });
                            bool clarSpeakNow;
                            wb.AddNarration("248 comes from 5 network bits: 128+64+32+16+8 = 248.", out clarSpeakNow);
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 70, Y = 110, Text = "5 network bits: 128 + 64 + 32 + 16 + 8 = 248", ColorName = "cyan", SizeName = "lg" });
                            wb.ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 70, Y = 178, Text = "256 total values (0..255) - 248 = 8 (block size)", ColorName = "yellow", SizeName = "md" });
                            wb.DisarmClarificationInsert();

                            if (!clarSpeakNow || wb.StepCount != 6 || wb.CurrentStepIndex != 2 ||
                                !wb.IsCurrentStepClarification ||
                                wb.NarrationHeaderText.IndexOf("CLARIFICATION", StringComparison.OrdinalIgnoreCase) < 0 ||
                                wb.NarrationBodyText.IndexOf("128+64+32+16+8", StringComparison.Ordinal) < 0 ||
                                wb.NextButtonText != "Resume Step 3 \u25B6" ||
                                wb.GetVisibleStrokeCount(2) != 2)
                            {
                                Console.Error.WriteLine(
                                    "FAIL: Whiteboard Step 2 clarification insertion invalid (steps=" + wb.StepCount +
                                    ", cur=" + wb.CurrentStepIndex + ", isClar=" + wb.IsCurrentStepClarification +
                                    ", hdr='" + wb.NarrationHeaderText + "', next='" + wb.NextButtonText +
                                    "', strokes=" + wb.GetVisibleStrokeCount(2) + ")"
                                );
                                return 100;
                            }

                            // Next button must seamlessly resume original Step 3 (Number Line), with Steps 4 & 5 intact!
                            wb.StepNext(true); // Original Step 3 -> index 3
                            if (wb.CurrentStepIndex != 3 || wb.IsCurrentStepClarification ||
                                !wb.NarrationBodyText.StartsWith("Count by eights", StringComparison.Ordinal) ||
                                wb.GetVisibleStrokeCount(3) != 8)
                            {
                                Console.Error.WriteLine(
                                    "FAIL: Whiteboard Resume Step 3 after clarification invalid (cur=" + wb.CurrentStepIndex +
                                    ", body='" + wb.NarrationBodyText + "', strokes=" + wb.GetVisibleStrokeCount(3) + ")"
                                );
                                return 101;
                            }
                            wb.StepNext(false); // Original Step 4 -> index 4
                            wb.StepNext(false); // Original Step 5 -> index 5 (Final Answers)
                            if (wb.CurrentStepIndex != 5 || wb.NextButtonText != "Done \u2713" ||
                                !wb.NarrationBodyText.StartsWith("Finally, add one", StringComparison.Ordinal) ||
                                wb.GetVisibleStrokeCount(5) != 7)
                            {
                                Console.Error.WriteLine("FAIL: Whiteboard Steps 4-5 after mid-lesson clarification were not preserved intact");
                                return 102;
                            }

                            // Verify say-only clarification keeps parent step's diagram visible (StartsFreshPage == false)
                            wb.StepBack(false); // Step 4 (idx 4)
                            wb.StepBack(false); // Step 3 (idx 3)
                            wb.StepBack(false); // Clarify 2 (idx 2)
                            wb.StepBack(false); // Step 2 (idx 1)
                            int step2StrokesBeforeSayOnly = wb.GetVisibleStrokeCount(1);
                            wb.ArmClarificationInsert();
                            bool sayOnlySpeak;
                            wb.AddNarration("Quick tip: an octet has 256 possible numbers from 0 through 255.", out sayOnlySpeak);
                            wb.DisarmClarificationInsert();
                            if (!sayOnlySpeak || !wb.IsCurrentStepClarification || wb.CurrentStepIndex != 2 ||
                                wb.GetVisibleStrokeCount(2) != step2StrokesBeforeSayOnly)
                            {
                                Console.Error.WriteLine("FAIL: Say-only clarification did not preserve Step 2 diagram on canvas");
                                return 103;
                            }

                            // Verify v0.3.0 Updraft Board Pro Upgrades: Copy Notes Markdown, DrawSpeed cycling, Eraser + Undo, Speaking indicator
                            string mdNotes = wb.BuildMarkdownNotes();
                            if (string.IsNullOrWhiteSpace(mdNotes) ||
                                mdNotes.IndexOf("# Subnetting 65.109.92.5/21", StringComparison.Ordinal) < 0 ||
                                mdNotes.IndexOf("## Step 1", StringComparison.Ordinal) < 0 ||
                                mdNotes.IndexOf("### Clarification (Step 2)", StringComparison.Ordinal) < 0 ||
                                mdNotes.IndexOf("255.255.248.0", StringComparison.Ordinal) < 0)
                            {
                                Console.Error.WriteLine("FAIL: WhiteboardForm.BuildMarkdownNotes output missing expected lesson structure");
                                return 108;
                            }

                            double lastSpeedEvent = 0.0;
                            wb.DrawSpeedChanged += delegate(double spd) { lastSpeedEvent = spd; };
                            double sFast = wb.CycleDrawSpeed();
                            double sSlow = wb.CycleDrawSpeed();
                            double sNorm = wb.CycleDrawSpeed();
                            if (Math.Abs(sFast - 1.45) > 0.01 || Math.Abs(sSlow - 0.7) > 0.01 ||
                                Math.Abs(sNorm - 1.0) > 0.01 || Math.Abs(lastSpeedEvent - 1.0) > 0.01 ||
                                wb.SpeedButtonText != "1\u00D7")
                            {
                                Console.Error.WriteLine("FAIL: WhiteboardForm DrawSpeed cycling invalid (" + sFast + "/" + sSlow + "/" + sNorm + ")");
                                return 109;
                            }

                            wb.AddUserStrokeForTest(new List<PointF> { new PointF(200f, 200f), new PointF(320f, 200f) }, "yellow");
                            int countAfterDraw = wb.UserStrokeCount;
                            int erasedCnt = wb.EraseUserStrokesNear(new PointF(260f, 204f), 20f);
                            int countAfterErase = wb.UserStrokeCount;
                            wb.UndoUserStroke();
                            int countAfterUndoErase = wb.UserStrokeCount;
                            wb.UndoUserStroke();
                            int countAfterUndoDraw = wb.UserStrokeCount;
                            if (countAfterDraw != 1 || erasedCnt != 1 || countAfterErase != 0 ||
                                countAfterUndoErase != 1 || countAfterUndoDraw != 0)
                            {
                                Console.Error.WriteLine(
                                    "FAIL: WhiteboardForm Eraser + Undo cycle invalid (draw=" + countAfterDraw +
                                    ", erased=" + erasedCnt + ", afterErase=" + countAfterErase +
                                    ", afterUndoErase=" + countAfterUndoErase + ", afterUndoDraw=" + countAfterUndoDraw + ")"
                                );
                                return 110;
                            }

                            wb.SetSpeaking(true);
                            if (!wb.IsSpeaking)
                            {
                                Console.Error.WriteLine("FAIL: WhiteboardForm.SetSpeaking(true) failed");
                                return 111;
                            }
                            wb.SetSpeaking(false);

                            // Verify v0.5.0 WhiteboardForm Saved pill header + ExportSession -> LoadSavedSession round-trip
                            string wbHdrDetail;
                            if (!wb.VerifyHeaderLayout(out wbHdrDetail))
                            {
                                Console.Error.WriteLine("FAIL: WhiteboardForm header Saved/Speed pill layout invalid: " + wbHdrDetail);
                                return 115;
                            }
                            SavedBoardSession exportedSess = wb.ExportSession();
                            if (exportedSess == null || exportedSess.Steps == null || exportedSess.Steps.Count < 5 ||
                                exportedSess.Title != "Subnetting 65.109.92.5/21")
                            {
                                Console.Error.WriteLine("FAIL: WhiteboardForm.ExportSession returned invalid snapshot");
                                return 116;
                            }
                            int exportedSteps = exportedSess.Steps.Count;
                            using (var wb2 = new WhiteboardForm())
                            {
                                wb2.AutoSaveEnabled = false;
                                wb2.LoadSavedSession(exportedSess);
                                if (wb2.LessonTitle != "Subnetting 65.109.92.5/21" ||
                                    wb2.StepCount != exportedSteps ||
                                    wb2.CurrentStepIndex != 0 ||
                                    !wb2.NarrationBodyText.StartsWith("First, look at the /21", StringComparison.Ordinal) ||
                                    wb2.GetVisibleStrokeCount(0) < 3)
                                {
                                    Console.Error.WriteLine(
                                        "FAIL: WhiteboardForm.LoadSavedSession round-trip mismatch (title='" + wb2.LessonTitle +
                                        "', steps=" + wb2.StepCount + ", cur=" + wb2.CurrentStepIndex + ", strokes=" + wb2.GetVisibleStrokeCount(0) + ")"
                                    );
                                    return 117;
                                }
                                wb2.Hide();
                            }

                            wb.SetClarifyBarVisible(false, false);
                            wb.Hide();
                        }

                        // Verify remote-visibility safeguard, visible-by-default setting, and safe VoiceEngine init
                        bool remoteDetected = Win32.IsRemoteDesktopOrScreenCastActive();
                        string prevVisEnv = Environment.GetEnvironmentVariable("UPDRAFT_VISIBLE");
                        try
                        {
                            Environment.SetEnvironmentVariable("UPDRAFT_VISIBLE", "1");
                            if (!Win32.IsRemoteDesktopOrScreenCastActive())
                            {
                                Console.Error.WriteLine("FAIL: Win32.IsRemoteDesktopOrScreenCastActive() did not honor UPDRAFT_VISIBLE=1");
                                return 89;
                            }
                        }
                        finally
                        {
                            Environment.SetEnvironmentVariable("UPDRAFT_VISIBLE", prevVisEnv);
                        }
                        var visDefaults = new AppSettings();
                        if (!visDefaults.LetModelSeeFreefall)
                        {
                            Console.Error.WriteLine("FAIL: AppSettings default LetModelSeeFreefall should be true (remoteDetected=" + remoteDetected + ")");
                            return 90;
                        }
                        using (var safeVoice = new VoiceEngine())
                        {
                            safeVoice.StopSpeaking();
                        }

                        // Verify GitHub Auto-Updater (SemVer, trusted URL allowlist, release JSON parsing, defaults, and Dark/Light UI)
                        string updaterErr;
                        if (!AppUpdater.SelfTest(out updaterErr))
                        {
                            Console.Error.WriteLine("FAIL: AppUpdater.SelfTest failed: " + updaterErr);
                            return 91;
                        }
                        var updDefaults = new AppSettings();
                        if (!updDefaults.AutoCheckUpdates)
                        {
                            Console.Error.WriteLine("FAIL: AppSettings default AutoCheckUpdates should be true");
                            return 92;
                        }
                        for (int uti = 0; uti < checkThemes.Length; uti++)
                        {
                            FreefallTheme.ApplyTheme(checkThemes[uti]);
                            var aboutSettings = new AppSettings { Provider = "chatgpt:", Mode = "auto", ThemeMode = checkThemes[uti] };
                            using (var aboutDlg = new SettingsDialog(aboutSettings, new Dictionary<string, string>(), null, 6, "Ready"))
                            using (var aboutBmp = new Bitmap(aboutDlg.Width, aboutDlg.Height))
                            {
                                string aboutDetail;
                                if (!aboutDlg.VerifyAboutTab(out aboutDetail))
                                {
                                    Console.Error.WriteLine("FAIL: Settings About tab check failed (" + checkThemes[uti] + "): " + aboutDetail);
                                    return 93;
                                }
                                aboutDlg.DrawToBitmap(aboutBmp, new Rectangle(0, 0, aboutDlg.Width, aboutDlg.Height));
                            }
                            using (var bannerMain = new MainForm(aboutSettings))
                            using (var bannerBmp = new Bitmap(bannerMain.Width, bannerMain.Height))
                            {
                                string bannerDetail;
                                if (!bannerMain.VerifyUpdateBannerLayout(out bannerDetail))
                                {
                                    Console.Error.WriteLine("FAIL: MainForm update banner check failed (" + checkThemes[uti] + "): " + bannerDetail);
                                    return 94;
                                }
                                bannerMain.DrawToBitmap(bannerBmp, new Rectangle(0, 0, bannerMain.Width, bannerMain.Height));
                            }

                            string fakeDoctorKey = "sk" + "-dummy-" + "0123456789abcdef012345";
                            var doctorKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                { "OPENAI_API_KEY", fakeDoctorKey }
                            };
                            var doctorLinks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                            {
                                { "codex", true },
                                { "antigravity", true },
                                { "claude", false }
                            };
                            const string sampleDoctorJson =
                                "{\"ok\":true,\"python\":\"3.13.14\",\"venv\":true," +
                                "\"whisper\":{\"installed\":true,\"model\":\"whisper:base.en\"}," +
                                "\"neural_tts\":{\"edge_tts\":true,\"kokoro_offline\":false}," +
                                "\"providers\":{\"codex_signed_in\":true,\"claude_cli\":false,\"ollama\":false}," +
                                "\"mcp_links\":{\"codex\":true,\"antigravity\":true,\"claude\":false}}";
                            using (var docDlg = new DoctorDialog(aboutSettings, doctorKeys, null, true, 8765, doctorLinks, false))
                            using (var docBmp = new Bitmap(docDlg.Width, docDlg.Height))
                            {
                                IntPtr docHandle = docDlg.Handle;
                                docDlg.ApplyDoctorJsonForTest(sampleDoctorJson);
                                string docDetail = "";
                                if (docHandle == IntPtr.Zero || !docDlg.VerifyLayout(out docDetail))
                                {
                                    Console.Error.WriteLine("FAIL: DoctorDialog layout check failed (" + checkThemes[uti] + "): " + (docDetail ?? "null handle"));
                                    return 112;
                                }
                                string docReport = docDlg.BuildDiagnosticReport();
                                if (string.IsNullOrWhiteSpace(docReport) ||
                                    docReport.IndexOf(fakeDoctorKey, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    docReport.IndexOf("Local Brain & Python Runtime", StringComparison.Ordinal) < 0)
                                {
                                    Console.Error.WriteLine("FAIL: DoctorDialog diagnostic report invalid or leaked secret (" + checkThemes[uti] + ")");
                                    return 113;
                                }
                                docDlg.DrawToBitmap(docBmp, new Rectangle(0, 0, docDlg.Width, docDlg.Height));
                            }
                        }
                        FreefallTheme.ApplyTheme("dark");

                        // Verify v0.4.0 sentence-by-sentence streaming TTS splitter self-test
                        string streamTtsErr;
                        if (!VoiceEngine.SelfTestStreaming(out streamTtsErr))
                        {
                            Console.Error.WriteLine("FAIL: VoiceEngine.SelfTestStreaming failed: " + streamTtsErr);
                            return 114;
                        }

                        // Verify v0.5.0 core engines (ScreenWatcher, RoutineRecorder, BoardHistoryStore, SafetyHooks PTT,
                        // Snip-to-Ask 1:1 capture, DaVinci Ctrl+K, RoutineManagerDialog & Settings Shortcuts/Voice Dark+Light)
                        string v050Err;
                        if (!ScreenWatcher.SelfTest(out v050Err))
                        {
                            Console.Error.WriteLine("FAIL: ScreenWatcher.SelfTest failed: " + v050Err);
                            return 118;
                        }
                        if (!RoutineRecorder.SelfTest(out v050Err))
                        {
                            Console.Error.WriteLine("FAIL: RoutineRecorder.SelfTest failed: " + v050Err);
                            return 119;
                        }
                        if (!BoardHistoryStore.SelfTest(out v050Err))
                        {
                            Console.Error.WriteLine("FAIL: BoardHistoryStore.SelfTest failed: " + v050Err);
                            return 120;
                        }
                        if (!SafetyHooks.SelfTestHotkeys(out v050Err))
                        {
                            Console.Error.WriteLine("FAIL: SafetyHooks.SelfTestHotkeys failed: " + v050Err);
                            return 121;
                        }
                        if (AppUpdater.CompareSemVer(AppUpdater.CurrentVersion, "0.5.0") < 0)
                        {
                            Console.Error.WriteLine("FAIL: AppUpdater.CurrentVersion expected >= 0.5.0, got " + AppUpdater.CurrentVersion);
                            return 122;
                        }
                        string prettyMath = WhiteboardForm.BeautifyMathTypography("x^2 + 2 * 3 <= sqrt(pi) -> infinity");
                        if (prettyMath.IndexOf('\u00B2') < 0 || prettyMath.IndexOf('\u00D7') < 0 ||
                            prettyMath.IndexOf('\u2264') < 0 || prettyMath.IndexOf('\u221A') < 0 ||
                            prettyMath.IndexOf('\u03C0') < 0 || prettyMath.IndexOf('\u2192') < 0 ||
                            prettyMath.IndexOf('\u221E') < 0)
                        {
                            Console.Error.WriteLine("FAIL: WhiteboardForm.BeautifyMathTypography mismatch: " + prettyMath);
                            return 126;
                        }
                        string keptIp = WhiteboardForm.BeautifyMathTypography("65.109.92.5/21 SELECT *");
                        if (keptIp != "65.109.92.5/21 SELECT *")
                        {
                            Console.Error.WriteLine("FAIL: WhiteboardForm.BeautifyMathTypography altered non-math text: " + keptIp);
                            return 127;
                        }
                        using (var wbExportTest = new WhiteboardForm())
                        {
                            wbExportTest.LoadSampleVisualLesson(true);
                            string htmlSheet = wbExportTest.BuildStudySheetHtml();
                            if (string.IsNullOrEmpty(htmlSheet) ||
                                htmlSheet.IndexOf("data:image/png;base64,", StringComparison.Ordinal) < 0 ||
                                htmlSheet.IndexOf("Step 1 of", StringComparison.Ordinal) < 0)
                            {
                                Console.Error.WriteLine("FAIL: WhiteboardForm.BuildStudySheetHtml invalid output");
                                return 128;
                            }
                        }
                        using (var patchDlg = new CodePatchDiffDialog(new ConfirmPromptEvent
                        {
                            ConfirmId = "self-test-patch",
                            Summary = "PATCH_DIFF:app.py (+1/-1 lines)\n--- a/app.py\n+++ b/app.py\n@@ -1 +1 @@\n-old = 1\n+new = 2"
                        }))
                        {
                            if (patchDlg.Text.IndexOf("app.py", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                Console.Error.WriteLine("FAIL: CodePatchDiffDialog title missing filename");
                                return 129;
                            }
                        }

                        // Regression test: multi-step Guide clarification replaces old marks, updates step count,
                        // speaks/shows Clarify Step 1 without interrupting, and queues Clarify Steps 2..N cleanly!
                        var gwClar = new GuideWalkthrough();
                        bool gwSpeak;
                        gwClar.AddSay("Original step 1", out gwSpeak);
                        gwClar.AddSay("Original step 2", out gwSpeak);
                        gwClar.NextStep(); // now on Step 2/2
                        bool gwPaint, gwReplace;
                        gwClar.AddMark(new ScreenMark { Kind = MarkKind.Highlight, Rect = new Rectangle(10, 10, 50, 15) }, null, out gwPaint, out gwReplace);

                        gwClar.ArmClarificationInsert();
                        var cSnap1 = gwClar.AddSay("Clarify step 1", out gwSpeak);
                        if (!gwSpeak || cSnap1 == null || cSnap1.Index != 2 || cSnap1.Total != 3 || cSnap1.Step.SayText != "Clarify step 1")
                        {
                            Console.Error.WriteLine("FAIL: GuideWalkthrough clarify step 1 did not activate cleanly");
                            return 130;
                        }
                        gwClar.AddMark(new ScreenMark { Kind = MarkKind.Point, P1 = new Point(225, 43), Label = "FK" }, new Point(225, 43), out gwPaint, out gwReplace);
                        if (!gwPaint || !gwReplace)
                        {
                            Console.Error.WriteLine("FAIL: GuideWalkthrough clarify step 1 mark did not request replaceExistingMarks");
                            return 131;
                        }
                        var cSnap2 = gwClar.AddSay("Clarify step 2", out gwSpeak);
                        if (gwSpeak || cSnap2 == null || cSnap2.Index != 2 || cSnap2.Total != 4 || cSnap2.Step.SayText != "Clarify step 1")
                        {
                            Console.Error.WriteLine("FAIL: GuideWalkthrough clarify step 2 interrupted active clarify step 1");
                            return 132;
                        }
                        gwClar.AddMark(new ScreenMark { Kind = MarkKind.Highlight, Rect = new Rectangle(277, 451, 326, 29) }, null, out gwPaint, out gwReplace);
                        if (gwPaint)
                        {
                            Console.Error.WriteLine("FAIL: GuideWalkthrough clarify step 2 mark painted live on top of step 1!");
                            return 133;
                        }
                        gwClar.DisarmClarificationInsert();
                        var nextClar = gwClar.NextStep();
                        if (nextClar == null || nextClar.Step.SayText != "Clarify step 2" || nextClar.Step.Marks.Count != 1)
                        {
                            Console.Error.WriteLine("FAIL: GuideWalkthrough NextStep did not advance to queued clarify step 2");
                            return 134;
                        }

                        var sampleRoutines = new List<SavedRoutine>
                        {
                            new SavedRoutine
                            {
                                Id = "r1",
                                Name = "Export YouTube Clip",
                                AppHint = "Resolve",
                                Steps = new List<RoutineStep>
                                {
                                    new RoutineStep { Kind = "key", Keys = "shift+8", DelayMs = 100 },
                                    new RoutineStep { Kind = "click", X = 240, Y = 420, Button = "left", DelayMs = 120 }
                                }
                            },
                            new SavedRoutine
                            {
                                Id = "r2",
                                Name = "Morning Workspace",
                                AppHint = "Code",
                                Steps = new List<RoutineStep>
                                {
                                    new RoutineStep { Kind = "key", Keys = "ctrl+`", DelayMs = 80 }
                                }
                            }
                        };

                        for (int vti = 0; vti < checkThemes.Length; vti++)
                        {
                            FreefallTheme.ApplyTheme(checkThemes[vti]);
                            var v050Settings = new AppSettings
                            {
                                Provider = "chatgpt:",
                                Mode = "auto",
                                ThemeMode = checkThemes[vti],
                                PttHotkey = vti == 0 ? "Alt+Space" : "F9"
                            };
                            using (var scDlg = new SettingsDialog(v050Settings, new Dictionary<string, string>(), null, 4, "Ready"))
                            using (var scBmp = new Bitmap(scDlg.Width, scDlg.Height))
                            {
                                string scDetail;
                                if (!scDlg.VerifyShortcutsTab(out scDetail))
                                {
                                    Console.Error.WriteLine("FAIL: Settings Shortcuts tab check failed (" + checkThemes[vti] + "): " + scDetail);
                                    return 123;
                                }
                                scDlg.DrawToBitmap(scBmp, new Rectangle(0, 0, scDlg.Width, scDlg.Height));
                            }
                            using (var rmDlg = new RoutineManagerDialog(sampleRoutines))
                            using (var rmBmp = new Bitmap(rmDlg.Width, rmDlg.Height))
                            {
                                string rmDetail;
                                if (!rmDlg.VerifyLayout(out rmDetail))
                                {
                                    Console.Error.WriteLine("FAIL: RoutineManagerDialog layout check failed (" + checkThemes[vti] + "): " + rmDetail);
                                    return 124;
                                }
                                rmDlg.DrawToBitmap(rmBmp, new Rectangle(0, 0, rmDlg.Width, rmDlg.Height));
                            }
                            using (var dvPal = new CommandPaletteDialog("Resolve", new List<string> { "Resolve" }, defMacros, v050Settings))
                            {
                                dvPal.SetFilterQuery("silence");
                                int silCount = dvPal.FilteredCount;
                                dvPal.SetFilterQuery("captions");
                                int capCount = dvPal.FilteredCount;
                                dvPal.SetFilterQuery("snip");
                                int snipCount = dvPal.FilteredCount;
                                dvPal.SetFilterQuery("watch");
                                int watchCount = dvPal.FilteredCount;
                                dvPal.SetFilterQuery("routine");
                                int routCount = dvPal.FilteredCount;
                                if (silCount < 1 || capCount < 1 || snipCount < 1 || watchCount < 1 || routCount < 2)
                                {
                                    Console.Error.WriteLine("FAIL: v0.5.0 CommandPalette items missing (sil=" + silCount + ", cap=" + capCount + ", snip=" + snipCount + ", watch=" + watchCount + ", rout=" + routCount + ")");
                                    return 125;
                                }
                            }
                        }
                        FreefallTheme.ApplyTheme("dark");

                        Console.WriteLine(
                            "SELF-TEST OK: displays=" + displays.Count +
                            ", frame=" + frame.Width + "x" + frame.Height + " (" + frame.JpegBytes.Length + " B)" +
                            ", target=" + autoTarget +
                            ", multimon-ui=ok, dpapi=ok, layered-alpha=ok, drop-flight=ok, epic-pen=ok, bubble-dismiss=ok, target-preview=ok, pause-resume=ok, follow-up=ok, voice-tab-dark-light=ok, action-effects=ok, handsfree-vad=ok, macros=ok, vk-pro=ok, typing-plan=ok, virt-coords=ok, auto-mode=ok, guide-steps=ok, icons=ok, ico=ok, sound-cues=ok, disclosure=ok, history=ok, slider=ok, darkfield=ok, waveform=ok, command-palette=ok, mini-hud=ok, wake-word=ok, cli-status=ok, single-instance=ok, dialogs=ok, mainform=380px, theme-light-dark=ok, acrylic=ok, app-launcher=ok, elevenlabs-tts=ok, voice-pack=ok, taskbar-clearance=ok, overlay-nonfullscreen=ok, whiteboard=ok, done-answer=ok, remote-visibility=ok, updater=ok, clarify-flow=ok, v030-ui=ok, doctor-ui=ok, streaming-tts=ok, v050-features=ok, guide-gate=enforced"
                        );
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SELF-TEST EXCEPTION: " + ex);
                return 1;
            }
        }
    }
}
