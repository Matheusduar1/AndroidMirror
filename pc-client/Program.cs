using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace AndroidMirror
{
    public static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int command);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private const int AttachParentProcess = -1;
        private const int SwRestore = 9;

        // Tambem usado pelo instalador (AppMutex) para saber se o app esta aberto.
        private const string InstanceMutexName = "PulseMirror.SingleInstance";

        [STAThread]
        public static int Main(string[] args)
        {
            bool headless = HasFlag(args, "--headless");
            if (headless || HasFlag(args, "--self-test") || HasFlag(args, "--probe-device"))
            {
                AttachConsole(AttachParentProcess);
                return RunConsoleMode(args, headless);
            }

            using var instanceMutex = new Mutex(true, InstanceMutexName, out bool isFirstInstance);
            if (!isFirstInstance)
            {
                FocusExistingWindow();
                return 0;
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                return RunApp(args, headless: false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"O PulseMirror encontrou um erro e precisa fechar:\n\n{ex.Message}",
                    "PulseMirror",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 1;
            }
        }

        private static bool HasFlag(string[] args, string flag) =>
            args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        private static void FocusExistingWindow()
        {
            using var current = Process.GetCurrentProcess();
            foreach (Process other in Process.GetProcessesByName(current.ProcessName))
            {
                using (other)
                {
                    IntPtr handle = other.Id == current.Id ? IntPtr.Zero : other.MainWindowHandle;
                    if (handle != IntPtr.Zero)
                    {
                        if (IsIconic(handle))
                        {
                            ShowWindow(handle, SwRestore);
                        }
                        SetForegroundWindow(handle);
                        return;
                    }
                }
            }
        }

        private static int RunConsoleMode(string[] args, bool headless)
        {
            if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    SelfTest.RunAsync().GetAwaiter().GetResult();
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("SELF_TEST_FAILED: " + ex);
                    return 1;
                }
            }

            if (args.Any(a => string.Equals(a, "--probe-device", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    return RunProbeDeviceAsync().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("PROBE_FAILED: " + ex);
                    return 1;
                }
            }

            return RunApp(args, headless);
        }

        private static int RunApp(string[] args, bool headless)
        {
            int requestedPort = ParsePortArg(args);
            int port = requestedPort > 0 ? requestedPort : FindFreePort();

            var adb = new AdbService();
            using var audioPlayer = new WaveOutAudioPlayer();
            var session = new MirrorSessionManager(adb, audioPlayer, AppSettings.Load());

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                // Sem isto o ASP.NET usa (e monitora) a pasta de onde o app foi chamado.
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

            var app = builder.Build();
            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15)
            });

            string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (!Directory.Exists(wwwroot))
            {
                wwwroot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "wwwroot"));
            }

            // O servidor e so para esta interface: outros sites abertos no navegador nao podem
            // conversar com ele (nem via DNS rebinding) e assim controlar o celular.
            app.Use(async (context, next) =>
            {
                string host = context.Request.Host.Host;
                string origin = context.Request.Headers.Origin.ToString();
                bool hostAllowed = host == "127.0.0.1" || host == "localhost";
                bool originAllowed = origin.Length == 0 || origin == $"http://{context.Request.Host}";
                if (!hostAllowed || !originAllowed)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next(context);
            });

            var fileProvider = new PhysicalFileProvider(wwwroot);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });

            app.Map("/ws", async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    return;
                }
                using var ws = await context.WebSockets.AcceptWebSocketAsync();
                await session.HandleWebSocketAsync(ws, context.RequestAborted);
            });

            app.MapGet("/api/health", () => Results.Ok(new
            {
                ok = true,
                connected = session.IsConnected,
                adbPath = adb.AdbPath
            }));

            app.StartAsync().GetAwaiter().GetResult();
            string url = $"http://127.0.0.1:{port}";

            if (headless)
            {
                Console.WriteLine($"MIRROR_WEB_URL={url}");
                Console.Out.Flush();
                using var stopEvent = new ManualResetEventSlim(false);
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    stopEvent.Set();
                };
                stopEvent.Wait();
            }
            else
            {
                Application.Run(new MirrorForm(url));
            }

            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            adb.ShutdownOwnedServerAsync().GetAwaiter().GetResult();
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 0;
        }

        private static async System.Threading.Tasks.Task<int> RunProbeDeviceAsync()
        {
            var adb = new AdbService();
            var devices = await adb.ListDevicesAsync();
            var target = devices.FirstOrDefault(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                Console.Error.WriteLine("PROBE_FAILED: nenhum dispositivo ADB online encontrado.");
                return 1;
            }

            using var audioPlayer = new WaveOutAudioPlayer();
            await using var session = new MirrorSessionManager(adb, audioPlayer);
            session.OnWarn += msg => Console.WriteLine("PROBE_WARN: " + msg);

            await session.ConnectAndroidAsync(target.Serial, 1280, 8_000_000, 60, "output");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (session.VideoWidth <= 0 && sw.ElapsedMilliseconds < 5000)
            {
                await System.Threading.Tasks.Task.Delay(50);
            }
            if (session.VideoWidth <= 0 || session.VideoHeight <= 0)
            {
                throw new InvalidOperationException("Nao recebeu metadados de video (META) do dispositivo.");
            }

            await System.Threading.Tasks.Task.Delay(1500);
            Console.WriteLine($"PROBE_OK model={session.DeviceModel} res={session.VideoWidth}x{session.VideoHeight} audio={session.AudioActive}");
            await session.DisconnectAsync();
            return 0;
        }

        private static int ParsePortArg(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(args[i + 1], out int p) && p > 0 && p <= 65535)
                {
                    return p;
                }
            }
            return 0;
        }

        private static int FindFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
