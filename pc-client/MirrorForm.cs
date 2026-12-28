using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AndroidMirror
{
    public sealed class MirrorForm : Form
    {
        private const string WebView2DownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

        private readonly string _url;
        private readonly WebView2 _webView;
        private FormWindowState _stateBeforeFullscreen;
        private Rectangle _boundsBeforeFullscreen;

        public MirrorForm(string url)
        {
            _url = url;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "PulseMirror — Android + Áudio";
            ClientSize = new Size(1120, 780);
            MinimumSize = new Size(760, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(13, 15, 22);
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(13, 15, 22)
            };
            Controls.Add(_webView);
            ResumeLayout(false);

            Load += async (_, _) => await InitWebViewAsync();
        }

        private async Task InitWebViewAsync()
        {
            try
            {
                string userDataDir = Path.Combine(AppSettings.DataDirectory, "WebView2");
                Directory.CreateDirectory(userDataDir);

                var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await _webView.EnsureCoreWebView2Async(env);

                CoreWebView2 core = _webView.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                // F5, Ctrl+F, F12 etc. do navegador atrapalhariam o teclado enviado ao celular.
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.ContainsFullScreenElementChanged += (_, _) => SetFullscreen(core.ContainsFullScreenElement);
                core.ProcessFailed += (_, e) =>
                {
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                    {
                        core.Reload();
                    }
                };
                _webView.Source = new Uri(_url);
                _webView.Focus();
            }
            catch (WebView2RuntimeNotFoundException)
            {
                DialogResult answer = MessageBox.Show(
                    this,
                    "O PulseMirror precisa do Microsoft Edge WebView2, que não está instalado neste PC.\n\n"
                    + "Sim: baixar o instalador oficial da Microsoft (depois abra o PulseMirror de novo).\n"
                    + "Não: usar a interface no seu navegador agora (Chrome ou Edge).",
                    "PulseMirror",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    OpenExternal(WebView2DownloadUrl);
                    Close();
                }
                else
                {
                    OpenInBrowser();
                }
            }
            catch (Exception ex) when (!IsDisposed)
            {
                MessageBox.Show(
                    this,
                    $"Erro ao iniciar a interface: {ex.Message}\n\nEla será aberta no seu navegador.",
                    "PulseMirror",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                OpenInBrowser();
            }
        }

        private void OpenInBrowser()
        {
            _webView.Visible = false;
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.White,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = $"PulseMirror aberto no navegador:\n{_url}\n\nMantenha esta janela aberta enquanto estiver usando."
            });
            OpenExternal(_url);
        }

        private static void OpenExternal(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
        }

        // requestFullscreen() so preenche o controle WebView2; a janela precisa acompanhar.
        private void SetFullscreen(bool fullscreen)
        {
            if (fullscreen)
            {
                _stateBeforeFullscreen = WindowState;
                _boundsBeforeFullscreen = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                WindowState = FormWindowState.Normal; // de Maximized direto, a barra de tarefas continuaria visivel
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = _boundsBeforeFullscreen;
                WindowState = _stateBeforeFullscreen;
            }
        }
    }
}
