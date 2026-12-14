# 👁️ pc-watchdog

**Descubra exatamente quem mexeu no seu PC enquanto você estava fora — sem falsos positivos de bots.**

`pc-watchdog` é um monitor leve e nativo para Windows que detecta **apenas atividade física humana** (mouse e teclado reais), ignora automações e bots em execução, registra cada ação de forma humanizada e captura fotos pela webcam automaticamente.

## ✨ Principais recursos

- **Filtro anti-bot nativo**: utiliza hooks de baixo nível do Windows (`WH_MOUSE_LL` e `WH_KEYBOARD_LL`) e descarta eventos injetados por software (`LLMHF_INJECTED` / `LLKHF_INJECTED`), permitindo deixar seus bots rodando à noite sem disparar alarmes falsos.
- **Logs humanizados (UI Automation)**: em vez de coordenadas cruas, registra ações legíveis em `eventos.log`, como:
  - `Entrou no app "WhatsApp"`
  - `Clicou em "João Silva" no app "WhatsApp"`
  - `Digitou/pesquisou "..." no campo "Pesquisar"`
  - `Arrastou/moveu o mouse` e `Rolou a tela no app "..."`
- **Privacidade preservada**: campos de senha (`IsPassword`) nunca têm seu conteúdo lido ou gravado — apenas registra que houve digitação em um campo de senha.
- **Captura automática pela webcam**: tira fotos em `fotos/` via `ffmpeg` com cooldown configurável para evitar spam de imagens.
- **Zero dependências pesadas**: código C# compilado diretamente com o `csc.exe` nativo do .NET Framework do Windows.

## 📋 Requisitos

- Windows 10/11 (.NET Framework 4.x)
- [`ffmpeg`](https://www.gyan.dev/ffmpeg/builds/) no `PATH` (`winget install Gyan.FFmpeg`)
- Webcam compatível com DirectShow

## 🛠️ Como compilar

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

## ▶️ Como usar

Dê um duplo clique em `pc-watchdog.exe` (aguarda 5 segundos para você se afastar do PC) ou execute via terminal:

```powershell
.\pc-watchdog.exe --grace 5 --cooldown 5
```

Pressione `Ctrl+C` ou feche a janela para encerrar.
