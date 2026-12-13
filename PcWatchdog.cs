using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;

public static class Program
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint VK_RETURN = 0x0D;

    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private enum EventKind { Move, Click, Scroll, Key }

    private struct RawEvent
    {
        public EventKind Kind;
        public int X;
        public int Y;
        public string Button;
        public bool IsEnter;
        public DateTime Time;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    private static IntPtr _mouseHook = IntPtr.Zero;
    private static IntPtr _kbdHook = IntPtr.Zero;
    private static LowLevelProc _mouseProc;
    private static LowLevelProc _kbdProc;

    private static readonly ConcurrentQueue<RawEvent> _eventQueue = new ConcurrentQueue<RawEvent>();
    private static volatile bool _photoRequested = false;
    private static DateTime _lastMoveQueued = DateTime.MinValue;
    private static DateTime _lastScrollQueued = DateTime.MinValue;

    public static bool IsHumanMouseFlags(uint flags)
    {
        return (flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0;
    }

    public static bool IsHumanKeyboardFlags(uint flags)
    {
        return (flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) == 0;
    }

    public static string CleanWindowTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "Desconhecido";
        title = title.Trim();
        if (title.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && title.Contains("\\"))
            return Path.GetFileNameWithoutExtension(title);
        return title;
    }

    private static string Truncate(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s.Substring(0, max) + "...";
    }

    private static string FindFfmpeg()
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        string wingetLink = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        return File.Exists(wingetLink) ? wingetLink : null;
    }

    private static string DetectCamera(string ffmpegPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = "-hide_banner -list_devices true -f dshow -i dummy",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        using (var proc = Process.Start(psi))
        {
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            Match m = Regex.Match(err, "\"([^\"]+)\"\\s+\\(video\\)");
            return m.Success ? m.Groups[1].Value : null;
        }
    }

    private static string GetActiveWindowTitle()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return "Area de Trabalho";
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        return CleanWindowTitle(sb.ToString());
    }

    private static string TryDescribeElementAt(int x, int y)
    {
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(x, y));
            if (el == null) return null;
            string name = Truncate(el.Current.Name, 80);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch { return null; }
    }

    private static string TryDescribeFocusedInput()
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            if (el == null) return null;
            if (el.Current.IsPassword) return "[campo de senha]";
            string fieldName = Truncate(el.Current.Name, 40);
            object pat;
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
            {
                string val = Truncate(((ValuePattern)pat).Current.Value, 80);
                if (!string.IsNullOrEmpty(val))
                {
                    return string.IsNullOrEmpty(fieldName)
                        ? "\"" + val + "\""
                        : "\"" + val + "\" no campo \"" + fieldName + "\"";
                }
            }
            return string.IsNullOrEmpty(fieldName) ? null : "no campo \"" + fieldName + "\"";
        }
        catch { return null; }
    }

    private static IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
            if (IsHumanMouseFlags(info.flags))
            {
                DateTime now = DateTime.Now;
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN)
                {
                    string btn = msg == WM_LBUTTONDOWN ? "esquerdo" : (msg == WM_RBUTTONDOWN ? "direito" : "meio");
                    _eventQueue.Enqueue(new RawEvent { Kind = EventKind.Click, X = info.pt.x, Y = info.pt.y, Button = btn, Time = now });
                    _photoRequested = true;
                }
                else if (msg == WM_MOUSEWHEEL)
                {
                    _photoRequested = true;
                    if ((now - _lastScrollQueued).TotalSeconds >= 3.0)
                    {
                        _lastScrollQueued = now;
                        _eventQueue.Enqueue(new RawEvent { Kind = EventKind.Scroll, X = info.pt.x, Y = info.pt.y, Time = now });
                    }
                }
                else if (msg == WM_MOUSEMOVE)
                {
                    _photoRequested = true;
                    if ((now - _lastMoveQueued).TotalSeconds >= 4.0)
                    {
                        _lastMoveQueued = now;
                        _eventQueue.Enqueue(new RawEvent { Kind = EventKind.Move, X = info.pt.x, Y = info.pt.y, Time = now });
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                var info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                if (IsHumanKeyboardFlags(info.flags))
                {
                    _eventQueue.Enqueue(new RawEvent
                    {
                        Kind = EventKind.Key,
                        IsEnter = (info.vkCode == VK_RETURN),
                        Time = DateTime.Now
                    });
                    _photoRequested = true;
                }
            }
        }
        return CallNextHookEx(_kbdHook, nCode, wParam, lParam);
    }

    private static void WriteLog(string logFile, DateTime time, string text)
    {
        string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}", time, text);
        File.AppendAllText(logFile, line + Environment.NewLine);
        Console.WriteLine(line);
    }

    private static void TakePhoto(string ffmpegPath, string cameraName, string photosDir, string logFile)
    {
        string file = Path.Combine(photosDir, string.Format("foto_{0:yyyyMMdd_HHmmss}.jpg", DateTime.Now));
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = string.Format("-y -hide_banner -loglevel error -f dshow -i video=\"{0}\" -frames:v 1 \"{1}\"", cameraName, file),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi))
            {
                if (proc != null)
                {
                    proc.WaitForExit(8000);
                    if (proc.ExitCode == 0 && File.Exists(file))
                    {
                        WriteLog(logFile, DateTime.Now, "Foto salva: " + Path.GetFileName(file));
                    }
                    else
                    {
                        string err = proc.StandardError.ReadToEnd().Trim();
                        Console.WriteLine("[AVISO] Falha ao capturar foto: " + err);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[AVISO] Erro ao executar ffmpeg: " + ex.Message);
        }
    }

    private static int RunSelfTest(string ffmpegPath, string cameraName)
    {
        if (!IsHumanMouseFlags(0) || IsHumanMouseFlags(1) || IsHumanMouseFlags(2)) return 2;
        if (!IsHumanKeyboardFlags(0) || IsHumanKeyboardFlags(0x10) || IsHumanKeyboardFlags(0x02)) return 3;
        if (CleanWindowTitle(@"C:\Users\x\pc-watchdog.exe") != "pc-watchdog") return 4;
        if (string.IsNullOrEmpty(ffmpegPath) || string.IsNullOrEmpty(cameraName)) return 5;
        Console.WriteLine("SELF-TEST OK | ffmpeg=" + ffmpegPath + " | camera=" + cameraName);
        return 0;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        int graceSeconds = 5;
        int cooldownSeconds = 5;
        string cameraName = null;
        bool selfTest = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--grace" && i + 1 < args.Length) int.TryParse(args[++i], out graceSeconds);
            else if (args[i] == "--cooldown" && i + 1 < args.Length) int.TryParse(args[++i], out cooldownSeconds);
            else if (args[i] == "--camera" && i + 1 < args.Length) cameraName = args[++i];
            else if (args[i] == "--self-test") selfTest = true;
        }

        string ffmpegPath = FindFfmpeg();
        if (string.IsNullOrEmpty(ffmpegPath))
        {
            Console.Error.WriteLine("ERRO: ffmpeg.exe nao encontrado no PATH.");
            return 1;
        }

        if (string.IsNullOrEmpty(cameraName))
        {
            cameraName = DetectCamera(ffmpegPath);
            if (string.IsNullOrEmpty(cameraName))
            {
                Console.Error.WriteLine("ERRO: Nenhuma camera DirectShow encontrada.");
                return 1;
            }
        }

        if (selfTest) return RunSelfTest(ffmpegPath, cameraName);

        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string photosDir = Path.Combine(baseDir, "fotos");
        string logFile = Path.Combine(baseDir, "eventos.log");
        Directory.CreateDirectory(photosDir);

        Console.WriteLine("Camera selecionada: " + cameraName);
        Console.WriteLine("Logs: " + logFile);
        Console.WriteLine("Fotos: " + photosDir);

        if (graceSeconds > 0)
        {
            Console.WriteLine("Iniciando em " + graceSeconds + " segundos... afaste-se do PC.");
            Thread.Sleep(graceSeconds * 1000);
        }

        WriteLog(logFile, DateTime.Now, "--- Monitoramento iniciado (Camera: " + cameraName + ") ---");
        Console.WriteLine("Monitoramento ATIVO (somente input fisico humano). Pressione Ctrl+C para parar.");

        _mouseProc = MouseCallback;
        _kbdProc = KeyboardCallback;
        using (var curProcess = Process.GetCurrentProcess())
        using (var curModule = curProcess.MainModule)
        {
            IntPtr hMod = GetModuleHandle(curModule.ModuleName);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
            _kbdHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        }

        if (_mouseHook == IntPtr.Zero || _kbdHook == IntPtr.Zero)
        {
            Console.Error.WriteLine("ERRO: Falha ao registrar hooks de mouse/teclado.");
            return 1;
        }

        var cts = new CancellationTokenSource();
        var worker = Task.Run(() =>
        {
            DateTime lastPhoto = DateTime.MinValue;
            DateTime lastClick = DateTime.MinValue;
            DateTime lastKey = DateTime.MinValue;
            bool typingPending = false;
            string typingApp = "";
            string lastWindow = "";

            Action flushTyping = () =>
            {
                if (!typingPending) return;
                typingPending = false;
                string info = TryDescribeFocusedInput();
                if (info == "[campo de senha]")
                    WriteLog(logFile, DateTime.Now, "Digitou em um campo de senha no app \"" + typingApp + "\"");
                else if (!string.IsNullOrEmpty(info))
                    WriteLog(logFile, DateTime.Now, "Digitou/pesquisou " + info + " no app \"" + typingApp + "\"");
                else
                    WriteLog(logFile, DateTime.Now, "Digitou no app \"" + typingApp + "\"");
            };

            while (!cts.Token.IsCancellationRequested)
            {
                RawEvent ev;
                while (_eventQueue.TryDequeue(out ev))
                {
                    string win = GetActiveWindowTitle();
                    if (win != lastWindow)
                    {
                        flushTyping();
                        lastWindow = win;
                        WriteLog(logFile, ev.Time, "Entrou no app \"" + win + "\"");
                    }

                    if (ev.Kind == EventKind.Click)
                    {
                        flushTyping();
                        lastClick = ev.Time;
                        string elName = TryDescribeElementAt(ev.X, ev.Y);
                        string btnDesc = ev.Button == "esquerdo" ? "" : (" com o botao " + ev.Button);
                        if (!string.IsNullOrEmpty(elName))
                            WriteLog(logFile, ev.Time, "Clicou" + btnDesc + " em \"" + elName + "\" no app \"" + win + "\"");
                        else
                            WriteLog(logFile, ev.Time, "Clicou" + btnDesc + " no app \"" + win + "\"");
                    }
                    else if (ev.Kind == EventKind.Scroll)
                    {
                        WriteLog(logFile, ev.Time, "Rolou a tela no app \"" + win + "\"");
                    }
                    else if (ev.Kind == EventKind.Move)
                    {
                        if ((ev.Time - lastClick).TotalSeconds >= 1.5 && !typingPending)
                            WriteLog(logFile, ev.Time, "Arrastou/moveu o mouse");
                    }
                    else if (ev.Kind == EventKind.Key)
                    {
                        typingPending = true;
                        typingApp = win;
                        lastKey = ev.Time;
                        if (ev.IsEnter) flushTyping();
                    }
                }

                if (typingPending && (DateTime.Now - lastKey).TotalSeconds >= 1.5)
                {
                    flushTyping();
                }

                if (_photoRequested)
                {
                    _photoRequested = false;
                    if ((DateTime.UtcNow - lastPhoto).TotalSeconds >= cooldownSeconds)
                    {
                        lastPhoto = DateTime.UtcNow;
                        TakePhoto(ffmpegPath, cameraName, photosDir, logFile);
                    }
                }

                Thread.Sleep(150);
            }
        });

        Console.CancelKeyPress += (s, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Application.ExitThread();
        };

        try
        {
            Application.Run();
        }
        finally
        {
            cts.Cancel();
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_kbdHook != IntPtr.Zero) UnhookWindowsHookEx(_kbdHook);
            worker.Wait(2000);
        }

        return 0;
    }
}
