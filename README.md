# PulseMirror

**PulseMirror** é uma plataforma leve e de baixa latência para espelhamento de tela, captura de áudio em tempo real e controle completo de dispositivos Android no Windows, idealizada e desenvolvida por **Matheus Duarte**.

O projeto foi concebido com foco em simplicidade, inicialização instantânea e zero dependências externas pesadas: toda a transmissão de vídeo, áudio e comandos de entrada acontece por um único túnel binário sobre ADB, utilizando hardware do próprio aparelho e aceleração nativa do Windows.

---

## Principais Recursos

- **Vídeo H.264 em Baixa Latência (60 FPS)**
  - Captura direta da tela em hardware (`MediaCodec`), com adaptação automática à rotação e mudança de resolução do aparelho.
  - Três perfis de qualidade selecionáveis na interface: **Rápido** (`720p · 4 Mbps`), **Equilibrado** (`1080p · 8 Mbps`) e **Máximo** (`Resolução Nativa · 16 Mbps`).
- **Áudio Digital em Tempo Real (`48 kHz · 16-bit Estéreo`)**
  - **Áudio Interno (Android 11+)**: direciona o som do sistema e dos aplicativos diretamente para os alto-falantes ou fones do PC.
  - **Áudio Interno (PC + Celular)**: reprodução simultânea no computador e no aparelho (Android 13+).
  - **Microfone do Celular**: captura o áudio ambiente pelo microfone do dispositivo.
  - **Sem Áudio**: modo dedicado apenas à imagem.
  - Controle ao vivo com **botão Mudo**, ganho de volume (**0% a 150%**) e **medidor visual de nível (VU Meter)**.
- **Controle Total pelo PC**
  - Cliques, gestos de arraste, rolagem com o scroll do mouse, botão direito (**Voltar**) e botão do meio (**Início**).
  - Digitação pelo teclado do computador e suporte a colagem direta de texto (`Ctrl+V`).
  - Barra lateral de atalhos rápidos: **Power**, **Volume +/-**, **Captura de Tela (PNG)**, **Tela Cheia**, **Voltar**, **Início** e **Apps Recentes**.
- **Conexão USB e Wi-Fi Integrada**
  - Detecção automática de dispositivos conectados via cabo USB ou rede local.
  - Ativação de **Wi-Fi via USB em 1 clique** (configura a porta TCP/IP do ADB e descobre o IP do aparelho automaticamente).
  - Suporte a conexão manual por **IP:porta** e **pareamento sem fio** do Android 11+.

---

## Arquitetura do Projeto

O **PulseMirror** é dividido em dois componentes enxutos que se comunicam por um protocolo binário próprio sobre um único `LocalServerSocket`:

### 1. `android-server/` (`pulsemirror-agent.jar`)
Agente Java compacto (~16 KB) enviado e executado sob demanda via `app_process` pelo ADB — **não instala aplicativos permanentes no celular e não exige acesso root**.

- **`PulseAgent.java` & `FrameChannelWriter.java`**: gerencia o ciclo de vida da sessão e multiplexa metadados, frames de vídeo, blocos de áudio PCM e avisos em um único fluxo contínuo.
- **`DisplayBridge.java` & `H264ScreenEncoder.java`**: cria o display espelhado via `DisplayManager` (com fallback para `SurfaceControl` em versões anteriores do Android), codifica em H.264 via `MediaCodec` e monitora alterações de orientação em tempo real.
- **`PcmAudioCapturer.java` & `ShellRuntimeBridge.java`**: inicializa o runtime de shell e a captura PCM `48000 Hz` estéreo via `AudioRecord` / `AudioPolicy` com compatibilidade para Android 11 até Android 16+.
- **`DeviceInputInjector.java`**: traduz eventos binários de toque, scroll, teclas e texto recebidos do PC para eventos nativos do Android via `InputManager`.

### 2. `pc-client/` (`AndroidMirror.exe`)
Aplicativo desktop Windows em **.NET 10** (`WinForms + WebView2`) com servidor local embutido:

- **`WaveOutAudioPlayer.cs`**: reproduz o stream PCM diretamente na placa de som do Windows via `winmm.dll` (`waveOut`), utilizando anel de buffers fixos e descarte inteligente anti-atraso para manter a latência mínima.
- **`AdbService.cs` & `MirrorSessionManager.cs`**: localiza o `adb.exe`, gerencia dispositivos USB/Wi-Fi, abre o túnel com o aparelho e faz a ponte em tempo real via WebSocket com a interface.
- **`MirrorForm.cs`, `Program.cs` & `wwwroot/`**: janela nativa escura com interface Web (`index.html`, `style.css`, `app.js`) que decodifica o vídeo H.264 diretamente na GPU usando **WebCodecs (`VideoDecoder`)**.

---

## Estrutura de Pastas

```text
android-mirror/
├── android-server/
│   └── src/com/pulsemirror/agent/  # Código-fonte Java do agente Android
├── pc-client/
│   ├── Resources/                  # Artefato compilado pulsemirror-agent.jar
│   ├── wwwroot/                    # Interface web e decodificador WebCodecs
│   ├── AdbService.cs
│   ├── MirrorForm.cs
│   ├── MirrorSessionManager.cs
│   ├── Program.cs
│   ├── SelfTest.cs
│   ├── WaveOutAudioPlayer.cs
│   └── AndroidMirror.csproj
├── .gitignore
├── build.ps1                       # Script automatizado de compilação (DEX + .NET 10)
├── Iniciar.bat                     # Atalho rápido para compilar (se necessário) e abrir o app
└── README.md
```

---

## Como Usar

1. No seu smartphone Android, ative as **Opções do Desenvolvedor** e habilite a **Depuração USB** *(em alguns aparelhos pode ser necessário habilitar também a opção de segurança para permitir entrada simulada via USB)*.
2. Conecte o celular ao PC via cabo USB e aceite a solicitação de autorização na tela do aparelho.
3. Execute o arquivo **`Iniciar.bat`** na raiz do projeto.
4. Selecione o dispositivo listado, escolha o modo de áudio e a qualidade desejada e clique em **Iniciar Espelhamento**.
5. *(Opcional)* Para usar sem cabo, clique em **Wi-Fi via USB** com o cabo conectado, aguarde a confirmação e desconecte o USB.

---

## Como Compilar e Testar

### Requisitos
- **JDK 11+** (compilação dos fontes Java do agente Android)
- **Android SDK** (`android.jar` + `d8` Build-Tools)
- **.NET 10 SDK** (Windows Desktop + ASP.NET Core)
- **Microsoft Edge WebView2 Runtime** (nativo no Windows 10/11)

### Compilação Completa
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

### Diagnóstico e Testes
```powershell
# Valida localização do ADB, pipeline de áudio WaveOut e protocolo binário simulado
.\pc-client\bin\Release\net10.0-windows\AndroidMirror.exe --self-test

# Testa a conexão real de vídeo e áudio com o primeiro aparelho conectado via ADB
.\pc-client\bin\Release\net10.0-windows\AndroidMirror.exe --probe-device
```

---

## Autor

Desenvolvido por **Matheus Duarte**.
