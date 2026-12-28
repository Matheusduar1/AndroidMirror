# PulseMirror

**PulseMirror** é uma plataforma leve e de baixa latência para espelhamento de tela, captura de áudio em tempo real e controle completo de dispositivos Android no Windows, idealizada e desenvolvida por **Matheus Duarte**.

![PulseMirror espelhando um Android](docs/tela.png)

## Baixar

### [⬇ Baixar a versão mais recente](https://github.com/Matheusduar1/AndroidMirror/releases/latest)

| Arquivo | Para quem |
| --- | --- |
| `PulseMirror-Setup-x.y.z.exe` | **Recomendado.** Instala, cria os atalhos e não pede senha de administrador. |
| `PulseMirror-x.y.z-portatil.zip` | Sem instalação: extraia a pasta inteira e abra o `AndroidMirror.exe`. |

**Requisitos:** Windows 10 (1809 ou mais novo) ou 11, 64 bits, e um celular com Android 8 ou mais novo. O som interno do celular exige Android 11. Não é preciso instalar .NET, ADB nem aplicativo no celular.

> **"O Windows protegeu o computador"?** O programa ainda não tem assinatura digital, por isso o aviso. Clique em **Mais informações → Executar assim mesmo**.

## Como Usar

1. No celular, abra **Configurações → Sobre o telefone** e toque 7 vezes em **Número da versão**. Isso libera as **Opções do desenvolvedor**.
2. Em **Opções do desenvolvedor**, ative a **Depuração USB**.
3. Ligue o celular ao PC pelo cabo USB e toque em **Permitir** no aviso que aparece na tela dele.
4. Abra o **PulseMirror**, escolha o áudio e a qualidade e clique em **Iniciar Espelhamento**.

**Para usar sem cabo:** com o cabo ainda ligado e os dois na mesma rede, clique em **Wi-Fi via USB**, espere a confirmação e desconecte o cabo.

### Problemas comuns

| O que acontece | O que fazer |
| --- | --- |
| "Nenhum aparelho detectado" | Confira a Depuração USB e teste outro cabo, pois alguns só carregam. Em certas marcas é preciso instalar o driver USB do fabricante. |
| "Autorize na tela do celular" | Desbloqueie o celular e toque em **Permitir** no aviso de depuração. |
| A imagem aparece, mas o toque não funciona | Em Xiaomi, Redmi e POCO, ative também **Depuração USB (Configurações de segurança)**. |
| O som está baixo | Aumente o volume do próprio celular pelos botões 🔊 da barra lateral. |
| Sem som no modo interno | Exige Android 11 ou mais novo, e alguns apps bloqueiam a captura. Experimente o modo **PC + Celular** (Android 13+). |
| A imagem trava | Escolha a qualidade **Rápido** ou use o cabo USB em vez do Wi-Fi. |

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
  - Digitação pelo teclado do computador, colagem direta de texto (`Ctrl+V`) e atalhos `Ctrl+A`, `Ctrl+C`, `Ctrl+X` e `Ctrl+Z`.
  - Barra lateral de atalhos rápidos: **Power**, **Volume +/-**, **Captura de Tela (PNG)**, **Tela Cheia**, **Voltar**, **Início** e **Apps Recentes**.
- **Conexão USB e Wi-Fi Integrada**
  - Detecção automática de dispositivos conectados via cabo USB ou rede local.
  - Ativação de **Wi-Fi via USB em 1 clique** (configura a porta TCP/IP do ADB e descobre o IP do aparelho automaticamente).
  - Suporte a conexão manual por **IP:porta** e **pareamento sem fio** do Android 11+.

---

## Arquitetura do Projeto

*Daqui em diante, a documentação é para quem quer mexer no código.*

O **PulseMirror** é dividido em dois componentes enxutos que se comunicam por um protocolo binário próprio sobre um único `LocalServerSocket`:

### 1. `android-server/` (`pulsemirror-agent.jar`)
Agente Java compacto (~18 KB) enviado e executado sob demanda via `app_process` pelo ADB — **não instala aplicativos permanentes no celular e não exige acesso root**.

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
AndroidMirror/
├── .github/workflows/release.yml   # Gera e publica o release a cada tag vX.Y.Z
├── android-server/
│   └── src/com/pulsemirror/agent/  # Código-fonte Java do agente Android
├── installer/                      # Script do Inno Setup e textos do pacote
├── pc-client/
│   ├── Resources/                  # Artefato compilado pulsemirror-agent.jar
│   ├── wwwroot/                    # Interface web e decodificador WebCodecs
│   ├── AdbService.cs
│   ├── AppSettings.cs
│   ├── MirrorForm.cs
│   ├── MirrorSessionManager.cs
│   ├── Program.cs
│   ├── SelfTest.cs
│   ├── WaveOutAudioPlayer.cs
│   └── AndroidMirror.csproj
├── build.ps1                       # Compila o agente (DEX) e o cliente (.NET 10)
├── release.ps1                     # Gera o instalador e o ZIP portátil em dist/
├── Iniciar.bat                     # Compila (se necessário) e abre a partir do código-fonte
├── CHANGELOG.md
└── README.md
```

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
# O "| Out-Host" faz o PowerShell esperar o resultado

# Valida localização do ADB, pipeline de áudio WaveOut e protocolo binário simulado
.\pc-client\bin\Release\net10.0-windows\AndroidMirror.exe --self-test | Out-Host

# Testa a conexão real de vídeo e áudio com o primeiro aparelho conectado via ADB
.\pc-client\bin\Release\net10.0-windows\AndroidMirror.exe --probe-device | Out-Host
```

### Publicar uma nova versão
1. Se mudou algo em `android-server/`, rode o `build.ps1` e inclua o novo `pulsemirror-agent.jar` no commit.
2. Atualize `<Version>` em `pc-client/AndroidMirror.csproj` e acrescente a seção da versão no `CHANGELOG.md`.
3. Envie a tag. O GitHub Actions gera o instalador e o ZIP e publica o release:

```powershell
git tag v1.2.0
git push origin v1.2.0
```

Para gerar os mesmos arquivos no seu PC, instale o [Inno Setup 6](https://jrsoftware.org/isinfo.php) e execute `.\release.ps1`.

---

## Autor

Desenvolvido por **Matheus Duarte**.
