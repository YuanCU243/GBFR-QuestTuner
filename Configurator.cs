using System;
using Reloaded.Mod.Interfaces;

namespace GbfrDbgQuestWatch
{
    /// <summary>
    /// Exposes the mod configuration to Reloaded-II's "Configure Mod" UI.
    /// Reloaded discovers this class by reflection.
    /// </summary>
    public sealed class Configurator : IConfiguratorV3, IConfiguratorV2, IConfiguratorV1
    {
        private string? _directory;

        public void SetModDirectory(string modDirectory)
        {
        }

        public void Migrate(string oldDirectory, string newDirectory)
        {
        }

        public void SetConfigDirectory(string configDirectory)
        {
            _directory = configDirectory;
        }

        public void SetContext(in ConfiguratorContext context)
        {
        }

        public bool TryRunCustomConfiguration()
        {
            return false;
        }

        public IConfigurable[] GetConfigurations()
        {
            return new IConfigurable[1] { Config.Load(_directory ?? throw new InvalidOperationException("Config directory not set.")) };
        }

        void IConfiguratorV3.SetContext(in ConfiguratorContext context)
        {
            SetContext(in context);
        }
    }
}
