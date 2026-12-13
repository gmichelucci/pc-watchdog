# pc-watchdog

Monitor de atividade física humana no Windows (mouse e teclado) que ignora eventos injetados por software/bots (`LLMHF_INJECTED` / `LLKHF_INJECTED`), registra ações humanizadas em `eventos.log` e captura fotos da webcam via `ffmpeg`.

## Requisitos

- Windows (.NET Framework 4.x / `csc.exe` nativo)
- `ffmpeg` no `PATH` (ex.: `winget install Gyan.FFmpeg`)
- Webcam compatível com DirectShow

## Como compilar

```powershell
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize /target:exe `
  /out:pc-watchdog.exe `
  /r:System.Windows.Forms.dll `
  /r:"$wpf\WindowsBase.dll" `
  /r:"$wpf\UIAutomationClient.dll" `
  /r:"$wpf\UIAutomationTypes.dll" `
  PcWatchdog.cs
```

## Como usar

```powershell
.\pc-watchdog.exe --grace 5 --cooldown 5
```

Pressione `Ctrl+C` ou feche a janela para parar.
