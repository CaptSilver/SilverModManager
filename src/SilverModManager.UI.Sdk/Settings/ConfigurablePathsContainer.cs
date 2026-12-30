using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.UI.Sdk.Settings;

public class ConfigurablePathsContainer : APropertyValueContainer<ConfigurablePath[], ConfigurablePathsContainerOption>
{
    public ConfigurablePathsContainer(
        ConfigurablePath[] value,
        ConfigurablePath[] defaultValue,
        PropertyConfig config) : base(value, defaultValue, config, ConfigurablePathsEqualityComparer.Instance)
    {
    }

    private sealed class ConfigurablePathsEqualityComparer : IEqualityComparer<ConfigurablePath[]>
    {
        public static readonly ConfigurablePathsEqualityComparer Instance = new();

        public bool Equals(ConfigurablePath[]? x, ConfigurablePath[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;

            for (var i = 0; i < x.Length; i++)
            {
                if (!ElementsEqual(x[i], y[i])) return false;
            }

            return true;
        }

        public int GetHashCode(ConfigurablePath[] obj)
        {
            var hash = new HashCode();
            foreach (var item in obj)
            {
                if (TryResolve(item, out var resolved))
                    hash.Add(resolved);
                else
                    hash.Add(item);
            }

            return hash.ToHashCode();
        }

        private static bool ElementsEqual(ConfigurablePath a, ConfigurablePath b)
        {
            if (a.Equals(b)) return true;
            return TryResolve(a, out var pathA) && TryResolve(b, out var pathB) && pathA.Equals(pathB);
        }

        private static bool TryResolve(ConfigurablePath path, out AbsolutePath resolved)
        {
            try
            {
                resolved = path.ToPath(FileSystem.Shared);
                return true;
            }
            catch (Exception)
            {
                resolved = default;
                return false;
            }
        }
    }
}
