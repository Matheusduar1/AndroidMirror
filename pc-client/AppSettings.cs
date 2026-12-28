using System;
using System.IO;
using System.Text.Json;

namespace AndroidMirror
{
    /// <summary>
    /// Preferencias do usuario, salvas em %LOCALAPPDATA%\AndroidMirror\settings.json.
    /// (O localStorage da interface nao serve: a porta local muda a cada execucao.)
    /// </summary>
    public sealed class AppSettings
    {
        public string Quality { get; set; } = "balanced";
        public string AudioMode { get; set; } = "output";
        public int Volume { get; set; } = 100;
        public bool Muted { get; set; }
        public string WifiEndpoint { get; set; } = "";

        public static string DataDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidMirror");

        private static string FilePath => Path.Combine(DataDirectory, "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                }
            }
            catch
            {
                // Arquivo corrompido: volta ao padrao em vez de impedir a abertura do app.
            }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
                // Preferencias sao opcionais; nunca derrubam a sessao.
            }
        }
    }
}
