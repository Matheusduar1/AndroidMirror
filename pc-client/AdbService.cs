using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AndroidMirror
{
    public sealed record AdbDeviceInfo(string Serial, string State, string Model, string Transport);

    public sealed class ServerTunnelHandle : IAsyncDisposable
    {
        public string Serial { get; }
        public int LocalPort { get; }
        public TcpClient Client { get; }
        public Process ServerProcess { get; }
        private readonly AdbService _adb;
        private int _disposed;

        public ServerTunnelHandle(AdbService adb, string serial, int localPort, TcpClient client, Process serverProcess)
        {
            _adb = adb;
            Serial = serial;
            LocalPort = localPort;
            Client = client;
            ServerProcess = serverProcess;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try { Client.Close(); } catch { }
            try
            {
                if (!ServerProcess.HasExited)
                {
                    ServerProcess.Kill(entireProcessTree: true);
                }
            }
            catch { }
            try { ServerProcess.Dispose(); } catch { }
            await _adb.RemoveForwardAsync(Serial, LocalPort);
        }
    }

    public sealed class AdbService
    {
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(30);

        private readonly string _adbPath;
        private readonly bool _ownsServer;

        public string AdbPath => _adbPath;

        public AdbService()
        {
            _adbPath = LocateAdb();
            // So encerramos o servidor ADB ao sair se ele for o embutido e nao existia antes de abrirmos.
            _ownsServer = IsBundledAdb(_adbPath) && !IsAdbServerRunning();
        }

        private static string BundledAdbPath => Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe");

        private static bool IsBundledAdb(string path) =>
            string.Equals(path, BundledAdbPath, StringComparison.OrdinalIgnoreCase);

        private static bool IsAdbServerRunning()
        {
            try
            {
                using var probe = new TcpClient();
                return probe.ConnectAsync(IPAddress.Loopback, 5037).Wait(300) && probe.Connected;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Encerra o servidor ADB iniciado por este app, para nao deixar processo orfao
        /// segurando o adb.exe (o que impediria atualizar ou apagar a pasta do programa).
        /// </summary>
        public async Task ShutdownOwnedServerAsync()
        {
            if (!_ownsServer)
            {
                return;
            }
            try
            {
                await RunAdbAsync(new[] { "kill-server" }, CancellationToken.None, TimeSpan.FromSeconds(4));
            }
            catch { }
        }

        public static string NormalizeAudioMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
        {
            "dup" => "dup",
            "mic" => "mic",
            "none" => "none",
            _ => "output"
        };

        /// <summary>Valida "host" ou "host:porta" digitado pelo usuario.</summary>
        public static string NormalizeEndpoint(string? endpoint, int? defaultPort)
        {
            string value = endpoint?.Trim() ?? "";
            Match m = Regex.Match(value, @"^(?<host>[A-Za-z0-9][A-Za-z0-9.\-]*)(:(?<port>\d{1,5}))?$");
            if (!m.Success)
            {
                throw new ArgumentException("Endereço inválido. Use o formato IP:porta, por exemplo 192.168.1.50:5555.");
            }
            if (!m.Groups["port"].Success)
            {
                if (defaultPort == null)
                {
                    throw new ArgumentException("Informe também a porta mostrada no celular (IP:porta).");
                }
                return $"{m.Groups["host"].Value}:{defaultPort}";
            }
            int port = int.Parse(m.Groups["port"].Value);
            if (port < 1 || port > 65535)
            {
                throw new ArgumentException("Porta inválida: use um número entre 1 e 65535.");
            }
            return $"{m.Groups["host"].Value}:{port}";
        }

        public static string LocateAdb()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME") ?? "";
            string androidSdkRoot = Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT") ?? "";

            string[] candidates = new[]
            {
                BundledAdbPath,
                Path.Combine(AppContext.BaseDirectory, "adb.exe"),
                Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe"),
                string.IsNullOrEmpty(androidHome) ? "" : Path.Combine(androidHome, "platform-tools", "adb.exe"),
                string.IsNullOrEmpty(androidSdkRoot) ? "" : Path.Combine(androidSdkRoot, "platform-tools", "adb.exe")
            };

            foreach (string candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string p = Path.Combine(dir.Trim(), "adb.exe");
                    if (File.Exists(p))
                    {
                        return p;
                    }
                }
            }

            return "adb.exe";
        }

        public static string LocateServerJar()
        {
            string[] candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Resources", "pulsemirror-agent.jar"),
                Path.Combine(AppContext.BaseDirectory, "pulsemirror-agent.jar"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Resources", "pulsemirror-agent.jar"))
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            throw new FileNotFoundException("Arquivo pulsemirror-agent.jar não encontrado. Reinstale o PulseMirror ou execute build.ps1.");
        }

        public static IReadOnlyList<AdbDeviceInfo> ParseDevicesOutput(string stdout)
        {
            var list = new List<AdbDeviceInfo>();
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return list;
            }

            string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("*", StringComparison.Ordinal))
                {
                    continue;
                }

                string[] parts = Regex.Split(line, @"\s+");
                if (parts.Length < 2)
                {
                    continue;
                }

                string serial = parts[0];
                string state = parts[1];
                string model = serial;
                foreach (string part in parts)
                {
                    if (part.StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                    {
                        model = part.Substring(6).Replace('_', ' ');
                        break;
                    }
                }

                bool isWifi = serial.Contains(':') || serial.Contains("_adb-tls-connect", StringComparison.OrdinalIgnoreCase);
                list.Add(new AdbDeviceInfo(serial, state, model, isWifi ? "Wi-Fi" : "USB"));
            }
            return list;
        }

        public async Task<IReadOnlyList<AdbDeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
        {
            var res = await RunAdbAsync(new[] { "devices", "-l" }, ct);
            if (res.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao listar dispositivos ADB: {res.StdErr}".Trim());
            }
            return ParseDevicesOutput(res.StdOut);
        }

        public async Task<string> ConnectWifiAsync(string endpoint, CancellationToken ct = default)
        {
            string target = NormalizeEndpoint(endpoint, 5555);
            var res = await RunAdbAsync(new[] { "connect", target }, ct);
            string msg = (res.StdOut + " " + res.StdErr).Trim();
            if (res.ExitCode != 0 || msg.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Não foi possível conectar em {target}. Confira se o PC e o celular estão na mesma rede. ({msg})");
            }
            return $"Conectado a {target}";
        }

        public async Task<string> PairWifiAsync(string endpoint, string pairingCode, CancellationToken ct = default)
        {
            string target = NormalizeEndpoint(endpoint, null);
            string code = pairingCode.Trim();
            if (!Regex.IsMatch(code, @"^\d{6}$"))
            {
                throw new ArgumentException("O código de pareamento tem 6 dígitos.");
            }
            var res = await RunAdbAsync(new[] { "pair", target, code }, ct);
            string msg = (res.StdOut + " " + res.StdErr).Trim();
            if (res.ExitCode != 0 || msg.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Falha ao parear via Wi-Fi. Gere um novo código no celular e tente de novo. ({msg})");
            }
            return "Pareado! Agora conecte usando o IP:porta da tela principal de Depuração por Wi-Fi.";
        }

        public async Task<string> EnableWifiFromUsbAsync(string serial, CancellationToken ct = default)
        {
            // O IP precisa ser lido antes do "tcpip": o comando reinicia o adbd e derruba o USB por alguns segundos.
            var ipRes = await RunAdbAsync(new[] { "-s", serial, "shell", "ip", "-f", "inet", "addr", "show", "wlan0" }, ct);
            Match m = Regex.Match(ipRes.StdOut, @"inet\s+(\d+\.\d+\.\d+\.\d+)/");
            if (!m.Success)
            {
                var routeRes = await RunAdbAsync(new[] { "-s", serial, "shell", "ip", "route" }, ct);
                m = Regex.Match(routeRes.StdOut, @"dev\s+wlan\d+.*?src\s+(\d+\.\d+\.\d+\.\d+)");
            }
            if (!m.Success)
            {
                throw new InvalidOperationException("Não foi possível descobrir o IP do celular. Verifique se o Wi-Fi dele está ligado e conectado.");
            }
            string endpoint = $"{m.Groups[1].Value}:5555";

            var tcpip = await RunAdbAsync(new[] { "-s", serial, "tcpip", "5555" }, ct);
            if (tcpip.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao ativar o modo Wi-Fi: {tcpip.StdErr}".Trim());
            }

            for (int attempt = 1; ; attempt++)
            {
                await Task.Delay(1000, ct);
                try
                {
                    await ConnectWifiAsync(endpoint, ct);
                    return endpoint;
                }
                catch (Exception ex) when (attempt < 5 && ex is not OperationCanceledException)
                {
                    // adbd ainda reiniciando
                }
            }
        }

        public async Task RemoveForwardAsync(string serial, int localPort)
        {
            try
            {
                await RunAdbAsync(new[] { "-s", serial, "forward", "--remove", $"tcp:{localPort}" }, CancellationToken.None);
            }
            catch { }
        }

        public async Task<ServerTunnelHandle> StartServerTunnelAsync(
            string serial,
            int maxSize,
            int bitrate,
            int maxFps,
            string audioMode,
            CancellationToken ct = default)
        {
            string jarPath = LocateServerJar();

            // Estes valores vao para a linha de comando do shell no Android: nunca repassar texto livre.
            audioMode = NormalizeAudioMode(audioMode);
            maxSize = Math.Clamp(maxSize, 0, 8192);
            bitrate = Math.Clamp(bitrate, 500_000, 100_000_000);
            maxFps = Math.Clamp(maxFps, 1, 240);

            // Stop any lingering server process
            try
            {
                await RunAdbAsync(new[] { "-s", serial, "shell", "pkill", "-f", "com.pulsemirror.agent.PulseAgent" }, ct);
            }
            catch { }

            var push = await RunAdbAsync(new[] { "-s", serial, "push", jarPath, "/data/local/tmp/pulsemirror-agent.jar" }, ct, PushTimeout);
            if (push.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao enviar pulsemirror-agent.jar: {push.StdErr}".Trim());
            }

            int localPort = FindFreeTcpPort();
            var fwd = await RunAdbAsync(new[] { "-s", serial, "forward", $"tcp:{localPort}", "localabstract:pulsemirror_stream" }, ct);
            if (fwd.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao criar túnel ADB forward: {fwd.StdErr}".Trim());
            }

            var psi = new ProcessStartInfo
            {
                FileName = _adbPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
            psi.ArgumentList.Add("shell");
            psi.ArgumentList.Add($"CLASSPATH=/data/local/tmp/pulsemirror-agent.jar app_process / com.pulsemirror.agent.PulseAgent {maxSize} {bitrate} {maxFps} {audioMode}");

            var proc = new Process { StartInfo = psi };
            try
            {
                StartAdbProcess(proc);
            }
            catch
            {
                proc.Dispose();
                await RemoveForwardAsync(serial, localPort);
                throw;
            }

            var stdOutLog = new StringBuilder();
            var stdErrLog = new StringBuilder();
            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            _ = Task.Run(async () =>
            {
                try
                {
                    string? line;
                    while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
                    {
                        stdOutLog.AppendLine(line);
                        if (line.Contains("PULSEMIRROR_AGENT_READY", StringComparison.Ordinal))
                        {
                            readyTcs.TrySetResult(true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    readyTcs.TrySetException(ex);
                }
                finally
                {
                    readyTcs.TrySetResult(false);
                }
            }, CancellationToken.None);

            _ = Task.Run(async () =>
            {
                try
                {
                    string? line;
                    while ((line = await proc.StandardError.ReadLineAsync()) != null)
                    {
                        stdErrLog.AppendLine(line);
                    }
                }
                catch { }
            }, CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var reg = timeoutCts.Token.Register(() => readyTcs.TrySetCanceled());

            bool ready = false;
            try
            {
                ready = await readyTcs.Task;
            }
            catch (OperationCanceledException)
            {
                await CleanupFailedStartAsync(serial, localPort, proc);
                throw new TimeoutException("Tempo esgotado aguardando o servidor iniciar no Android.");
            }

            if (!ready)
            {
                await CleanupFailedStartAsync(serial, localPort, proc);
                throw new InvalidOperationException(
                    $"Servidor encerrou no Android antes de ficar pronto. Out: {stdOutLog} Err: {stdErrLog}".Trim());
            }

            var tcp = new TcpClient { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(IPAddress.Loopback, localPort, ct);
            }
            catch
            {
                tcp.Dispose();
                await CleanupFailedStartAsync(serial, localPort, proc);
                throw;
            }

            return new ServerTunnelHandle(this, serial, localPort, tcp, proc);
        }

        private async Task CleanupFailedStartAsync(string serial, int localPort, Process proc)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            try { proc.Dispose(); } catch { }
            await RemoveForwardAsync(serial, localPort);
        }

        private static int FindFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbAsync(
            string[] args,
            CancellationToken ct,
            TimeSpan? timeout = null)
        {
            var psi = new ProcessStartInfo
            {
                FileName = _adbPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = new Process { StartInfo = psi };
            StartAdbProcess(proc);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? DefaultTimeout);
            try
            {
                Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);
                return (proc.ExitCode, await outTask, await errTask);
            }
            catch (OperationCanceledException)
            {
                // Sem entireProcessTree: o primeiro comando pode ter iniciado o servidor ADB como filho.
                try { proc.Kill(); } catch { }
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("O ADB demorou demais para responder. Reconecte o celular e tente novamente.");
            }
        }

        private void StartAdbProcess(Process proc)
        {
            try
            {
                proc.Start();
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(
                    $"Não foi possível executar o ADB ({_adbPath}). Reinstale o PulseMirror ou instale o Android Platform-Tools. ({ex.Message})", ex);
            }
        }
    }
}
