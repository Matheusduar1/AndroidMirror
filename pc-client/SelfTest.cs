using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AndroidMirror
{
    public static class SelfTest
    {
        public static async Task RunAsync()
        {
            Console.WriteLine("[1/4] Verificando pulsemirror-agent.jar e localizacao do adb.exe...");
            string jarPath = AdbService.LocateServerJar();
            if (!File.Exists(jarPath) || new FileInfo(jarPath).Length < 2000)
            {
                throw new InvalidOperationException($"pulsemirror-agent.jar invalido em {jarPath}");
            }

            string adbPath = AdbService.LocateAdb();
            if (!File.Exists(adbPath))
            {
                throw new InvalidOperationException($"adb.exe nao encontrado ({adbPath})");
            }

            CheckInputValidation();

            string sampleDevices = """
                List of devices attached
                R58N123456A            device product:o1s model:SM_G991B device:o1s transport_id:1
                192.168.1.42:5555      device product:coral model:Pixel_4_XL device:coral transport_id:2
                offline_id             offline transport_id:3
                """;
            var parsed = AdbService.ParseDevicesOutput(sampleDevices);
            if (parsed.Count != 3 || parsed[0].Transport != "USB" || parsed[0].Model != "SM G991B"
                || parsed[1].Transport != "Wi-Fi" || parsed[1].Model != "Pixel 4 XL")
            {
                throw new InvalidOperationException("Parser de dispositivos ADB falhou.");
            }

            string json = System.Text.Json.JsonSerializer.Serialize(
                new { type = "devices", devices = parsed }, MirrorSessionManager.JsonOptions);
            if (!json.Contains("\"serial\":", StringComparison.Ordinal)
                || !json.Contains("\"model\":", StringComparison.Ordinal)
                || !json.Contains("\"state\":", StringComparison.Ordinal)
                || !json.Contains("\"transport\":", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Serializacao JSON deve usar camelCase: {json}");
            }

            Console.WriteLine("[2/4] Testando WaveOutAudioPlayer (48kHz PCM + volume/mute)...");
            if (!WaveOutAudioPlayer.HasOutputDevice)
            {
                Console.WriteLine("      PULADO: este computador nao tem placa de som.");
            }
            else
            {
                using var player = new WaveOutAudioPlayer();
                if (!player.EnsureOpen())
                {
                    throw new InvalidOperationException($"Falha ao abrir WaveOutAudioPlayer: {player.LastError}");
                }
                player.Volume = 0.8f;
                player.Muted = false;

                // Generate 4096 bytes of quiet 440Hz sine test tone (~21.3ms)
                byte[] pcm = new byte[4096];
                for (int i = 0; i < 1024; i++)
                {
                    short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0) * 600);
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4, 2), sample);
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2, 2), sample);
                }
                player.SubmitPcm(pcm);
                if (player.CurrentLevel <= 0f)
                {
                    throw new InvalidOperationException("WaveOutAudioPlayer nao calculou nivel RMS.");
                }
                player.Muted = true;
                player.SubmitPcm(pcm);
                if (player.CurrentLevel != 0f)
                {
                    throw new InvalidOperationException("WaveOutAudioPlayer nao zerou nivel no mute.");
                }
                player.Reset();
            }

            Console.WriteLine("[3/4] Testando protocolo binario Android <-> PC via socket TCP simulado...");
            var receivedCommands = new List<byte[]>();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task serverTask = Task.Run(async () =>
            {
                using TcpClient accepted = await listener.AcceptTcpClientAsync(serverCts.Token);
                using NetworkStream ns = accepted.GetStream();

                // 0x01 META (1080x2400, audioActive=1, model="TestPhone")
                byte[] modelBytes = Encoding.UTF8.GetBytes("TestPhone");
                byte[] metaPayload = new byte[7 + modelBytes.Length];
                BinaryPrimitives.WriteUInt16BigEndian(metaPayload.AsSpan(0, 2), 1080);
                BinaryPrimitives.WriteUInt16BigEndian(metaPayload.AsSpan(2, 2), 2400);
                metaPayload[4] = 1;
                BinaryPrimitives.WriteUInt16BigEndian(metaPayload.AsSpan(5, 2), (ushort)modelBytes.Length);
                modelBytes.CopyTo(metaPayload.AsSpan(7));
                await WritePacketAsync(ns, 0x01, metaPayload);

                // 0x02 VIDEO_CONFIG (fake Annex-B SPS+PPS)
                await WritePacketAsync(ns, 0x02, new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x2A });

                // 0x03 VIDEO_KEYFRAME
                await WritePacketAsync(ns, 0x03, new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21 });

                // 0x05 AUDIO_PCM
                await WritePacketAsync(ns, 0x05, new byte[4096]);

                // Read 2 commands sent by MirrorSessionManager: 0x10 TOUCH (14 bytes) + 0x12 KEY (10 bytes)
                byte[] touchCmd = new byte[14];
                await ReadExactlyAsync(ns, touchCmd, 14, serverCts.Token);
                receivedCommands.Add(touchCmd);

                byte[] keyCmd = new byte[10];
                await ReadExactlyAsync(ns, keyCmd, 10, serverCts.Token);
                receivedCommands.Add(keyCmd);
            }, serverCts.Token);

            var adb = new AdbService();
            using var audioPlayer = new WaveOutAudioPlayer();
            await using var session = new MirrorSessionManager(adb, audioPlayer);

            var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, port);
            await session.AttachDirectTcpForTestAsync(client, "mock-serial");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while ((!session.IsConnected || session.VideoWidth != 1080 || !session.AudioActive) && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(25);
            }

            if (session.VideoWidth != 1080 || session.VideoHeight != 2400 || !session.AudioActive || session.DeviceModel != "TestPhone")
            {
                throw new InvalidOperationException("Metadados recebidos incorretos.");
            }

            await session.SendTouchAsync(0, 540, 1200, 1080, 2400);
            await session.SendKeyAsync(2, 3, 0); // HOME

            await serverTask;

            Console.WriteLine("[4/4] Validando comandos binarios recebidos pelo servidor simulado...");
            if (receivedCommands.Count != 2 || receivedCommands[0][0] != 0x10 || receivedCommands[1][0] != 0x12)
            {
                throw new InvalidOperationException("Comandos de entrada nao recebidos corretamente.");
            }

            int rxX = BinaryPrimitives.ReadInt32BigEndian(receivedCommands[0].AsSpan(2, 4));
            int rxY = BinaryPrimitives.ReadInt32BigEndian(receivedCommands[0].AsSpan(6, 4));
            int rxKey = BinaryPrimitives.ReadInt32BigEndian(receivedCommands[1].AsSpan(2, 4));
            if (rxX != 540 || rxY != 1200 || rxKey != 3)
            {
                throw new InvalidOperationException($"Payload de comando invalido: x={rxX}, y={rxY}, key={rxKey}");
            }

            Console.WriteLine("SELF_TEST_PASSED");
        }

        private static void CheckInputValidation()
        {
            if (AdbService.NormalizeEndpoint(" 192.168.1.50 ", 5555) != "192.168.1.50:5555"
                || AdbService.NormalizeEndpoint("192.168.1.50:41234", 5555) != "192.168.1.50:41234")
            {
                throw new InvalidOperationException("NormalizeEndpoint alterou um endereco valido.");
            }
            foreach (string bad in new[] { "", "-s", "1.2.3.4:99999", "1.2.3.4; reboot", "a b" })
            {
                try
                {
                    AdbService.NormalizeEndpoint(bad, 5555);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                throw new InvalidOperationException($"NormalizeEndpoint aceitou um endereco invalido: '{bad}'");
            }
            if (AdbService.NormalizeAudioMode("MIC") != "mic" || AdbService.NormalizeAudioMode("none; reboot") != "output")
            {
                throw new InvalidOperationException("NormalizeAudioMode deixou passar um modo desconhecido.");
            }
        }

        private static async Task WritePacketAsync(NetworkStream ns, byte type, byte[] payload)
        {
            byte[] hdr = new byte[5];
            hdr[0] = type;
            BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(1, 4), payload.Length);
            await ns.WriteAsync(hdr);
            if (payload.Length > 0)
            {
                await ns.WriteAsync(payload);
            }
            await ns.FlushAsync();
        }

        private static async Task ReadExactlyAsync(NetworkStream ns, byte[] buf, int count, CancellationToken ct)
        {
            int off = 0;
            while (off < count)
            {
                int r = await ns.ReadAsync(buf.AsMemory(off, count - off), ct);
                if (r == 0)
                {
                    throw new EndOfStreamException();
                }
                off += r;
            }
        }
    }
}
