using System;
using System.Collections.Generic;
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
        private readonly string _adbPath;

        public string AdbPath => _adbPath;

        public AdbService()
        {
            _adbPath = LocateAdb();
        }

        public static string LocateAdb()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME") ?? "";
            string androidSdkRoot = Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT") ?? "";

            string[] candidates = new[]
            {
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
            throw new FileNotFoundException("Arquivo pulsemirror-agent.jar nao encontrado. Execute build.ps1 primeiro.");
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
            string target = endpoint.Contains(':') ? endpoint.Trim() : $"{endpoint.Trim()}:5555";
            var res = await RunAdbAsync(new[] { "connect", target }, ct);
            string msg = (res.StdOut + " " + res.StdErr).Trim();
            if (res.ExitCode != 0 || msg.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(string.IsNullOrEmpty(msg) ? $"Falha ao conectar em {target}" : msg);
            }
            return msg;
        }

        public async Task<string> PairWifiAsync(string endpoint, string pairingCode, CancellationToken ct = default)
        {
            var res = await RunAdbAsync(new[] { "pair", endpoint.Trim(), pairingCode.Trim() }, ct);
            string msg = (res.StdOut + " " + res.StdErr).Trim();
            if (res.ExitCode != 0 || msg.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(string.IsNullOrEmpty(msg) ? "Falha ao parear via Wi-Fi" : msg);
            }
            return msg;
        }

        public async Task<string> EnableWifiFromUsbAsync(string serial, CancellationToken ct = default)
        {
            var tcpip = await RunAdbAsync(new[] { "-s", serial, "tcpip", "5555" }, ct);
            if (tcpip.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao ativar tcpip 5555: {tcpip.StdErr}".Trim());
            }

            await Task.Delay(800, ct);

            var ipRes = await RunAdbAsync(new[] { "-s", serial, "shell", "ip", "-f", "inet", "addr", "show", "wlan0" }, ct);
            Match m = Regex.Match(ipRes.StdOut, @"inet\s+(\d+\.\d+\.\d+\.\d+)/");
            if (!m.Success)
            {
                var routeRes = await RunAdbAsync(new[] { "-s", serial, "shell", "ip", "route" }, ct);
                m = Regex.Match(routeRes.StdOut, @"src\s+(\d+\.\d+\.\d+\.\d+)");
            }
            if (!m.Success)
            {
                throw new InvalidOperationException("Nao foi possivel descobrir o IP Wi-Fi (wlan0) do celular.");
            }

            string ip = m.Groups[1].Value;
            string connectMsg = await ConnectWifiAsync($"{ip}:5555", ct);
            return $"{ip}:5555 ({connectMsg})";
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

            // Stop any lingering server process
            try
            {
                await RunAdbAsync(new[] { "-s", serial, "shell", "pkill", "-f", "com.pulsemirror.agent.PulseAgent" }, ct);
            }
            catch { }

            var push = await RunAdbAsync(new[] { "-s", serial, "push", jarPath, "/data/local/tmp/pulsemirror-agent.jar" }, ct);
            if (push.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao enviar pulsemirror-agent.jar: {push.StdErr}".Trim());
            }

            int localPort = FindFreeTcpPort();
            var fwd = await RunAdbAsync(new[] { "-s", serial, "forward", $"tcp:{localPort}", "localabstract:pulsemirror_stream" }, ct);
            if (fwd.ExitCode != 0)
            {
                throw new InvalidOperationException($"Falha ao criar tunel ADB forward: {fwd.StdErr}".Trim());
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
            proc.Start();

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

        private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbAsync(string[] args, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = _adbPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await outTask, await errTask);
        }
    }
}
