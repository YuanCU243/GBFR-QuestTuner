using System;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Structs;

namespace GbfrDbgQuestWatch
{
    /// <summary>
    /// Mod configuration with slider controls (Reloaded-II Configure Mod UI).
    /// Health multipliers per difficulty tier: 0.5 - 5.0, step 0.5.
    /// </summary>
    public sealed class Config : IConfigurable
    {
        internal const string FileName = "Config.json";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private string? _path;

        [Browsable(false)]
        [JsonIgnore]
        public string ConfigName => "血量倍率配置";

        Action IConfigurable.Save => SaveFile;

        internal static Config Load(string directory, Action<string>? log = null)
        {
            string path = Path.Combine(directory, FileName);
            Config config;
            if (File.Exists(path))
            {
                try
                {
                    config = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), JsonOptions) ?? new Config();
                }
                catch
                {
                    config = new Config();
                }
            }
            else
            {
                config = new Config();
                config._path = path;
                try { config.SaveFile(); }
                catch { }
            }
            config._path = path;
            log?.Invoke("CONFIG_LOADED | " + path);
            return config;
        }

        internal static Config LoadFromModDirectory(string modDirectory)
        {
            return Load(Path.Combine(modDirectory, "Config.json"));
        }

        private void SaveFile()
        {
            string path = _path ?? throw new InvalidOperationException("Config path not bound.");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
    }
}






