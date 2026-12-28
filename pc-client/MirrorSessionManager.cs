using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AndroidMirror
{
    public sealed class MirrorSessionManager : IAsyncDisposable
    {
        private const byte TypeMeta = 0x01;
        private const byte TypeVideoConfig = 0x02;
        private const byte TypeVideoKeyframe = 0x03;
        private const byte TypeVideoDelta = 0x04;
        private const byte TypeAudioPcm = 0x05;
        private const byte TypeLogWarn = 0x06;

        private const byte CmdTouch = 0x10;
        private const byte CmdScroll = 0x11;
        private const byte CmdKey = 0x12;
        private const byte CmdText = 0x13;
        private const byte CmdRequestIdr = 0x14;

        private readonly AdbService _adb;
        private readonly WaveOutAudioPlayer _audioPlayer;
        private readonly AppSettings? _settings;
        private readonly ConcurrentDictionary<Guid, WebSocketClient> _clients = new();
        private readonly SemaphoreSlim _sessionLock = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private ServerTunnelHandle? _tunnel;
        private TcpClient? _directTcp;
        private NetworkStream? _stream;
        private CancellationTokenSource? _readCts;
        private Task? _readTask;
        private readonly Timer _telemetryTimer;

        private bool _connected;
        private string? _activeSerial;
        private string _deviceModel = "";
        private int _videoWidth;
        private int _videoHeight;
        private bool _audioActive;
        private string _audioMode = "output";
        private byte[]? _lastVideoConfig;

        private long _framesInWindow;
        private long _bytesInWindow;
        private int _lastFps;
        private double _lastBitrateMbps;

        private sealed class WebSocketClient
        {
            public readonly WebSocket Socket;
            public readonly SemaphoreSlim SendLock = new(1, 1);
            public WebSocketClient(WebSocket socket) => Socket = socket;
        }

        /// <param name="settings">Preferencias persistidas; null nos modos de teste, que nao gravam nada em disco.</param>
        public MirrorSessionManager(AdbService adb, WaveOutAudioPlayer audioPlayer, AppSettings? settings = null)
        {
            _adb = adb;
            _audioPlayer = audioPlayer;
            _settings = settings;
            if (settings != null)
            {
                _audioPlayer.Volume = settings.Volume / 100.0f;
                _audioPlayer.Muted = settings.Muted;
            }
            _telemetryTimer = new Timer(_ => _ = SendTelemetryTickAsync(), null, 200, 150);
        }

        public bool IsConnected => _connected;
        public int VideoWidth => _videoWidth;
        public int VideoHeight => _videoHeight;
        public bool AudioActive => _audioActive;
        public string DeviceModel => _deviceModel;
        public event Action<string>? OnWarn;

        public async Task HandleWebSocketAsync(WebSocket ws, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            var client = new WebSocketClient(ws);
            _clients[id] = client;

            try
            {
                await SendJsonToClientAsync(client, new
                {
                    type = "state",
                    connected = _connected,
                    serial = _activeSerial,
                    model = _deviceModel,
                    width = _videoWidth,
                    height = _videoHeight,
                    audioActive = _audioActive,
                    audioMode = _audioMode,
                    volume = Math.Round(_audioPlayer.Volume * 100),
                    muted = _audioPlayer.Muted,
                    settings = _settings
                }, ct);

                if (_connected && _lastVideoConfig != null)
                {
                    await SendBinaryToClientAsync(client, TypeVideoConfig, _lastVideoConfig, ct);
                    await SendRequestIdrAsync();
                }

                await SendDeviceListToClientAsync(client, ct);

                var buffer = new byte[65536];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    WebSocketReceiveResult result;
                    using var ms = new MemoryStream();
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                            return;
                        }
                        if (result.Count > 0)
                        {
                            ms.Write(buffer, 0, result.Count);
                        }
                    } while (!result.EndOfMessage);

                    byte[] msgBytes = ms.ToArray();
                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        await ForwardBinaryCommandToAndroidAsync(msgBytes);
                    }
                    else if (result.MessageType == WebSocketMessageType.Text)
                    {
                        await HandleJsonCommandAsync(client, Encoding.UTF8.GetString(msgBytes), ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                // SendLock nao e descartado: um broadcast em andamento ainda pode estar esperando por ele.
                _clients.TryRemove(id, out _);
            }
        }

        public async Task ConnectAndroidAsync(string serial, int maxSize, int bitrate, int maxFps, string audioMode, CancellationToken ct = default)
        {
            await _sessionLock.WaitAsync(ct);
            try
            {
                await DisconnectInternalAsync();
                _audioMode = audioMode;
                if (!string.Equals(audioMode, "none", StringComparison.OrdinalIgnoreCase))
                {
                    _audioPlayer.EnsureOpen();
                }

                _tunnel = await _adb.StartServerTunnelAsync(serial, maxSize, bitrate, maxFps, audioMode, ct);
                _stream = _tunnel.Client.GetStream();
                _activeSerial = serial;
                _connected = true;
                _lastVideoConfig = null;

                _readCts = new CancellationTokenSource();
                _readTask = Task.Run(() => ReadLoopAsync(_stream, _readCts.Token));

                await BroadcastJsonAsync(new
                {
                    type = "state",
                    connected = true,
                    serial = _activeSerial,
                    audioMode = _audioMode
                });
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        /// <summary>
        /// Used by --self-test to attach directly to a mock TCP server speaking the Android protocol.
        /// </summary>
        public async Task AttachDirectTcpForTestAsync(TcpClient client, string serial = "mock-device")
        {
            await _sessionLock.WaitAsync();
            try
            {
                await DisconnectInternalAsync();
                _directTcp = client;
                _stream = client.GetStream();
                _activeSerial = serial;
                _connected = true;
                _readCts = new CancellationTokenSource();
                _readTask = Task.Run(() => ReadLoopAsync(_stream, _readCts.Token));
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        public async Task DisconnectAsync()
        {
            await _sessionLock.WaitAsync();
            try
            {
                await DisconnectInternalAsync();
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        public async Task SendTouchAsync(byte action, int x, int y, ushort viewW, ushort viewH)
        {
            var packet = new byte[14];
            packet[0] = CmdTouch;
            packet[1] = action;
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(2, 4), x);
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(6, 4), y);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10, 2), viewW);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), viewH);
            await ForwardBinaryCommandToAndroidAsync(packet);
        }

        public async Task SendKeyAsync(byte action, int keyCode, int metaState = 0)
        {
            var packet = new byte[10];
            packet[0] = CmdKey;
            packet[1] = action;
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(2, 4), keyCode);
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(6, 4), metaState);
            await ForwardBinaryCommandToAndroidAsync(packet);
        }

        public async Task SendTextAsync(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            if (utf8.Length > ushort.MaxValue)
            {
                return;
            }
            var packet = new byte[3 + utf8.Length];
            packet[0] = CmdText;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1, 2), (ushort)utf8.Length);
            utf8.CopyTo(packet.AsSpan(3));
            await ForwardBinaryCommandToAndroidAsync(packet);
        }

        public async Task SendRequestIdrAsync()
        {
            await ForwardBinaryCommandToAndroidAsync(new[] { CmdRequestIdr });
        }

        /// <summary>Encerra a sessao apenas se ela ainda for a dona do stream que caiu.</summary>
        private async Task DisconnectIfCurrentAsync(NetworkStream stream)
        {
            await _sessionLock.WaitAsync();
            try
            {
                if (ReferenceEquals(_stream, stream))
                {
                    await DisconnectInternalAsync();
                }
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        private async Task DisconnectInternalAsync()
        {
            bool wasConnected = _connected;
            _connected = false;
            _activeSerial = null;
            _videoWidth = 0;
            _videoHeight = 0;
            _audioActive = false;
            _lastVideoConfig = null;
            _audioPlayer.Reset();

            if (_readCts != null)
            {
                try { _readCts.Cancel(); } catch { }
            }
            if (_tunnel != null)
            {
                await _tunnel.DisposeAsync();
                _tunnel = null;
            }
            if (_directTcp != null)
            {
                try { _directTcp.Close(); } catch { }
                _directTcp = null;
            }
            _stream = null;

            if (_readTask != null)
            {
                try { await _readTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                _readTask = null;
            }
            _readCts?.Dispose();
            _readCts = null;

            if (wasConnected)
            {
                await BroadcastJsonAsync(new { type = "state", connected = false });
            }
        }

        private async Task HandleJsonCommandAsync(WebSocketClient client, string json, CancellationToken ct)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                string cmd = root.TryGetProperty("cmd", out var cmdProp) ? cmdProp.GetString() ?? "" : "";

                switch (cmd)
                {
                    case "listDevices":
                        await SendDeviceListToClientAsync(client, ct);
                        break;

                    case "connect":
                    {
                        string serial = root.GetProperty("serial").GetString() ?? "";
                        int maxSize = root.TryGetProperty("maxSize", out var ms) ? ms.GetInt32() : 1280;
                        int bitrate = root.TryGetProperty("bitrate", out var br) ? br.GetInt32() : 8_000_000;
                        int maxFps = root.TryGetProperty("maxFps", out var fps) ? fps.GetInt32() : 60;
                        string audioMode = root.TryGetProperty("audioMode", out var am) ? am.GetString() ?? "output" : "output";
                        await ConnectAndroidAsync(serial, maxSize, bitrate, maxFps, audioMode, ct);
                        break;
                    }

                    case "disconnect":
                        await DisconnectAsync();
                        break;

                    case "enableWifi":
                    {
                        string serial = root.GetProperty("serial").GetString() ?? "";
                        RunInBackground(client, async () =>
                        {
                            string target = await _adb.EnableWifiFromUsbAsync(serial, ct);
                            RememberWifiEndpoint(target);
                            return $"Wi-Fi ativado em {target}. Já pode desconectar o cabo.";
                        }, ct);
                        break;
                    }

                    case "connectWifi":
                    {
                        string endpoint = root.GetProperty("endpoint").GetString() ?? "";
                        RunInBackground(client, async () =>
                        {
                            string msg = await _adb.ConnectWifiAsync(endpoint, ct);
                            RememberWifiEndpoint(endpoint);
                            return msg;
                        }, ct);
                        break;
                    }

                    case "pairWifi":
                    {
                        string endpoint = root.GetProperty("endpoint").GetString() ?? "";
                        string code = root.GetProperty("code").GetString() ?? "";
                        RunInBackground(client, () => _adb.PairWifiAsync(endpoint, code, ct), ct);
                        break;
                    }

                    case "key":
                    {
                        byte action = root.TryGetProperty("action", out var a) ? (byte)a.GetInt32() : (byte)2;
                        int keyCode = root.GetProperty("keyCode").GetInt32();
                        int meta = root.TryGetProperty("metaState", out var m) ? m.GetInt32() : 0;
                        await SendKeyAsync(action, keyCode, meta);
                        break;
                    }

                    case "text":
                    {
                        string text = root.GetProperty("text").GetString() ?? "";
                        await SendTextAsync(text);
                        break;
                    }

                    case "requestIdr":
                        await SendRequestIdrAsync();
                        break;

                    case "setVolume":
                    {
                        float volPct = root.GetProperty("volume").GetSingle();
                        _audioPlayer.Volume = volPct / 100.0f;
                        break;
                    }

                    case "saveSettings":
                    {
                        if (_settings != null)
                        {
                            _settings.Quality = root.GetProperty("quality").GetString() ?? _settings.Quality;
                            _settings.AudioMode = AdbService.NormalizeAudioMode(root.GetProperty("audioMode").GetString());
                            SaveSettings();
                        }
                        break;
                    }

                    case "setMute":
                    {
                        _audioPlayer.Muted = root.GetProperty("muted").GetBoolean();
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                await SendJsonToClientAsync(client, new { type = "error", message = ex.Message }, ct);
            }
        }

        /// <summary>
        /// Comandos de rede do ADB podem levar varios segundos; rodam fora do loop de recebimento
        /// para nao travar toque e teclado enquanto isso.
        /// </summary>
        private void RunInBackground(WebSocketClient client, Func<Task<string>> action, CancellationToken ct)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    string message = await action();
                    await SendJsonToClientAsync(client, new { type = "toast", message }, ct);
                    await SendDeviceListToClientAsync(client, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    await SendJsonToClientAsync(client, new { type = "error", message = ex.Message }, CancellationToken.None);
                }
            }, CancellationToken.None);
        }

        private void RememberWifiEndpoint(string endpoint)
        {
            if (_settings != null)
            {
                _settings.WifiEndpoint = endpoint.Trim();
                SaveSettings();
            }
        }

        private void SaveSettings()
        {
            if (_settings == null)
            {
                return;
            }
            lock (_settings)
            {
                _settings.Volume = (int)Math.Round(_audioPlayer.Volume * 100);
                _settings.Muted = _audioPlayer.Muted;
                _settings.Save();
            }
        }

        private async Task SendDeviceListToClientAsync(WebSocketClient client, CancellationToken ct)
        {
            try
            {
                var devices = await _adb.ListDevicesAsync(ct);
                await SendJsonToClientAsync(client, new { type = "devices", devices, adbPath = _adb.AdbPath }, ct);
            }
            catch (Exception ex)
            {
                await SendJsonToClientAsync(client, new { type = "error", message = ex.Message }, ct);
            }
        }

        private async Task ForwardBinaryCommandToAndroidAsync(byte[] payload)
        {
            NetworkStream? stream = _stream;
            if (stream == null || !_connected || payload.Length == 0)
            {
                return;
            }
            await _writeLock.WaitAsync();
            try
            {
                await stream.WriteAsync(payload);
            }
            catch
            {
                // Read loop handles disconnect cleanup
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] header = new byte[5];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await ReadExactlyAsync(stream, header, 5, ct);
                    byte type = header[0];
                    int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
                    if (length < 0 || length > 16 * 1024 * 1024)
                    {
                        throw new InvalidDataException($"Tamanho de pacote invalido: {length}");
                    }

                    byte[] payload = length > 0 ? new byte[length] : Array.Empty<byte>();
                    if (length > 0)
                    {
                        await ReadExactlyAsync(stream, payload, length, ct);
                    }

                    switch (type)
                    {
                        case TypeMeta:
                            ParseAndBroadcastMeta(payload);
                            break;

                        case TypeVideoConfig:
                            _lastVideoConfig = payload;
                            await BroadcastBinaryAsync(type, payload);
                            break;

                        case TypeVideoKeyframe:
                        case TypeVideoDelta:
                            Interlocked.Increment(ref _framesInWindow);
                            Interlocked.Add(ref _bytesInWindow, payload.Length);
                            await BroadcastBinaryAsync(type, payload);
                            break;

                        case TypeAudioPcm:
                            _audioPlayer.SubmitPcm(payload);
                            break;

                        case TypeLogWarn:
                        {
                            string msg = Encoding.UTF8.GetString(payload);
                            OnWarn?.Invoke(msg);
                            await BroadcastJsonAsync(new { type = "warn", message = msg });
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    await BroadcastJsonAsync(new { type = "warn", message = $"Conexão encerrada: {ex.Message}" });
                }
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                {
                    _ = Task.Run(() => DisconnectIfCurrentAsync(stream));
                }
            }
        }

        private void ParseAndBroadcastMeta(byte[] payload)
        {
            if (payload.Length < 7)
            {
                return;
            }
            int width = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(0, 2));
            int height = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2, 2));
            bool audioActive = payload[4] != 0;
            int modelLen = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(5, 2));
            string model = payload.Length >= 7 + modelLen
                ? Encoding.UTF8.GetString(payload, 7, modelLen)
                : "Android";

            _videoWidth = width;
            _videoHeight = height;
            _audioActive = audioActive;
            _deviceModel = model;

            _ = BroadcastJsonAsync(new
            {
                type = "meta",
                width,
                height,
                audioActive,
                model
            });
        }

        private int _telemetryTickCount;
        private long _windowStart = Stopwatch.GetTimestamp();

        private async Task SendTelemetryTickAsync()
        {
            if (_clients.IsEmpty)
            {
                return;
            }
            int tick = Interlocked.Increment(ref _telemetryTickCount);
            if (tick % 6 == 0) // ~0.9s window for fps & bitrate
            {
                long frames = Interlocked.Exchange(ref _framesInWindow, 0);
                long bytes = Interlocked.Exchange(ref _bytesInWindow, 0);
                long now = Stopwatch.GetTimestamp();
                double seconds = Math.Max(0.1, Stopwatch.GetElapsedTime(_windowStart, now).TotalSeconds);
                _windowStart = now;
                _lastFps = (int)Math.Round(frames / seconds);
                _lastBitrateMbps = Math.Round(bytes * 8.0 / seconds / 1_000_000.0, 1);
            }

            await BroadcastJsonAsync(new
            {
                type = "telemetry",
                audioLevel = Math.Round(_audioPlayer.CurrentLevel, 3),
                fps = _lastFps,
                bitrateMbps = _lastBitrateMbps
            });
        }

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
                if (read == 0)
                {
                    throw new EndOfStreamException("Stream encerrado pelo Android.");
                }
                offset += read;
            }
        }

        private async Task BroadcastBinaryAsync(byte packetType, byte[] payload)
        {
            if (_clients.IsEmpty)
            {
                return;
            }
            byte[] frame = new byte[1 + payload.Length];
            frame[0] = packetType;
            payload.CopyTo(frame.AsSpan(1));

            foreach (var client in _clients.Values)
            {
                if (client.Socket.State == WebSocketState.Open)
                {
                    await SendRawAsync(client, frame, WebSocketMessageType.Binary, CancellationToken.None);
                }
            }
        }

        private async Task SendBinaryToClientAsync(WebSocketClient client, byte packetType, byte[] payload, CancellationToken ct)
        {
            byte[] frame = new byte[1 + payload.Length];
            frame[0] = packetType;
            payload.CopyTo(frame.AsSpan(1));
            await SendRawAsync(client, frame, WebSocketMessageType.Binary, ct);
        }

        private async Task BroadcastJsonAsync(object payload)
        {
            if (_clients.IsEmpty)
            {
                return;
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            foreach (var client in _clients.Values)
            {
                if (client.Socket.State == WebSocketState.Open)
                {
                    await SendRawAsync(client, bytes, WebSocketMessageType.Text, CancellationToken.None);
                }
            }
        }

        private static async Task SendJsonToClientAsync(WebSocketClient client, object payload, CancellationToken ct)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            await SendRawAsync(client, bytes, WebSocketMessageType.Text, ct);
        }

        private static async Task SendRawAsync(WebSocketClient client, byte[] data, WebSocketMessageType msgType, CancellationToken ct)
        {
            try
            {
                await client.SendLock.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                if (client.Socket.State == WebSocketState.Open)
                {
                    await client.Socket.SendAsync(data, msgType, true, ct);
                }
            }
            catch { }
            finally
            {
                client.SendLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _telemetryTimer.Dispose();
            SaveSettings();
            await DisconnectAsync();
            _sessionLock.Dispose();
            _writeLock.Dispose();
        }
    }
}
