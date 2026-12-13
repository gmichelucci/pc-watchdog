<#
.SYNOPSIS
    Monitora apenas input fisico humano (mouse/teclado) e tira fotos pela webcam.
    Ignora eventos injetados por software/bots (LLMHF_INJECTED / LLKHF_INJECTED).
#>

param(
    [int]$GraceSeconds = 5,
    [int]$PhotoCooldownSeconds = 5,
    [string]$CameraName = ""
)

$ErrorActionPreference = "Stop"

# Garante que ffmpeg existe no PATH
$ffmpegCmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
if (-not $ffmpegCmd) {
    Write-Error "ffmpeg nao encontrado no PATH. Instale com: winget install Gyan.FFmpeg"
    exit 1
}

# Auto-detecta a primeira webcam DirectShow se nao foi informada
if ([string]::IsNullOrWhiteSpace($CameraName)) {
    $devOut = & ffmpeg -hide_banner -list_devices true -f dshow -i dummy 2>&1 | Out-String
    if ($devOut -match '"([^"]+)"\s+\(video\)') {
        $CameraName = $Matches[1]
    } else {
        Write-Error "Nenhuma camera encontrada via ffmpeg DirectShow."
        exit 1
    }
}

$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$photosDir = Join-Path $baseDir "fotos"
$logFile = Join-Path $baseDir "eventos.log"
New-Item -ItemType Directory -Path $photosDir -Force | Out-Null

$code = @'
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public static class HumanWatchdog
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

    // Flags de input injetado por software/bots no Windows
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

    private static readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
    private static volatile bool _photoRequested = false;
    private static DateTime _lastMoveLog = DateTime.MinValue;

    public static bool IsHumanMouseFlags(uint flags)
    {
        return (flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0;
    }

    public static bool IsHumanKeyboardFlags(uint flags)
    {
        return (flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) == 0;
    }

    private static string GetActiveWindowTitle()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return "(sem janela)";
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        string title = sb.ToString().Trim();
        return string.IsNullOrEmpty(title) ? "(sem titulo)" : title;
    }

    private static void RecordEvent(string kind, string detail)
    {
        string win = GetActiveWindowTitle();
        string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}{2} [App: {3}]",
            DateTime.Now, kind, string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")", win);
        _logQueue.Enqueue(line);
        _photoRequested = true;
    }

    private static IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (IsHumanMouseFlags(info.flags))
            {
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN)
                {
                    string btn = msg == WM_LBUTTONDOWN ? "esquerdo" : (msg == WM_RBUTTONDOWN ? "direito" : "meio");
                    RecordEvent("CLIQUE", btn + " em " + info.pt.x + "," + info.pt.y);
                }
                else if (msg == WM_MOUSEWHEEL)
                {
                    RecordEvent("SCROLL", info.pt.x + "," + info.pt.y);
                }
                else if (msg == WM_MOUSEMOVE)
                {
                    // Limita log de movimento a 1x por segundo para nao inundar o arquivo
                    if ((DateTime.UtcNow - _lastMoveLog).TotalSeconds >= 1.0)
                    {
                        _lastMoveLog = DateTime.UtcNow;
                        RecordEvent("MOUSE_MOVE", info.pt.x + "," + info.pt.y);
                    }
                    else
                    {
                        _photoRequested = true;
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
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (IsHumanKeyboardFlags(info.flags))
                {
                    // Nao grava a tecla exata para evitar capturar senhas; registra apenas o evento e o app ativo
                    RecordEvent("TECLADO", "tecla pressionada");
                }
            }
        }
        return CallNextHookEx(_kbdHook, nCode, wParam, lParam);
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
                        string msg = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] FOTO salva: {1}", DateTime.Now, Path.GetFileName(file));
                        File.AppendAllText(logFile, msg + Environment.NewLine);
                        Console.WriteLine(msg);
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

    public static void Run(string ffmpegPath, string cameraName, string photosDir, string logFile, int cooldownSeconds)
    {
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
            throw new InvalidOperationException("Falha ao registrar hooks de mouse/teclado.");
        }

        var cts = new CancellationTokenSource();
        var worker = Task.Run(() =>
        {
            DateTime lastPhoto = DateTime.MinValue;
            while (!cts.Token.IsCancellationRequested)
            {
                string line;
                while (_logQueue.TryDequeue(out line))
                {
                    File.AppendAllText(logFile, line + Environment.NewLine);
                    Console.WriteLine(line);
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
    }
}
'@

Add-Type -TypeDefinition $code -ReferencedAssemblies "System.Windows.Forms"

Write-Host "Camera selecionada: $CameraName"
Write-Host "Logs serao salvos em: $logFile"
Write-Host "Fotos serao salvas em: $photosDir"

if ($GraceSeconds -gt 0) {
    Write-Host "Iniciando em $GraceSeconds segundos... afaste-se do PC."
    Start-Sleep -Seconds $GraceSeconds
}

Add-Content -Path $logFile -Value ("[{0:yyyy-MM-dd HH:mm:ss}] --- MONITORAMENTO INICIADO (Camera: {1}) ---" -f (Get-Date), $CameraName)
Write-Host "Monitoramento ATIVO (somente input fisico humano). Pressione Ctrl+C para parar."

[HumanWatchdog]::Run($ffmpegCmd.Source, $CameraName, $photosDir, $logFile, $PhotoCooldownSeconds)
