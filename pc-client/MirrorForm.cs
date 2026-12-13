using System;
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
        private readonly string _url;
        private readonly WebView2 _webView;

        public MirrorForm(string url)
        {
            _url = url;
            Text = "PulseMirror — Android + Audio";
            Width = 1120;
            Height = 820;
            MinimumSize = new Size(760, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(13, 15, 22);

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(13, 15, 22)
            };
            Controls.Add(_webView);

            Load += async (_, _) => await InitWebViewAsync();
        }

        private async Task InitWebViewAsync()
        {
            try
            {
                string userDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AndroidMirror",
                    "WebView2");
                Directory.CreateDirectory(userDataDir);

                var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await _webView.EnsureCoreWebView2Async(env);

                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
                _webView.Source = new Uri(_url);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Erro ao inicializar WebView2: {ex.Message}\n\nVoce pode abrir manualmente no navegador: {_url}",
                    "PulseMirror",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }
}
