using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;

namespace LostFlag.Server.Configuration;

public static class RuntimeTierConfiguration
{
    public static void AddRuntimeTierDefaults(
        this ConfigurationManager configuration,
        string environmentName)
    {
        if (!Enum.TryParse<RuntimeTier>(
                configuration[RuntimeOptions.SectionName + ":Tier"],
                ignoreCase: true,
                out var runtimeTier))
        {
            return;
        }

        configuration.AddJsonFile(
            $"appsettings.{runtimeTier}.json",
            optional: true,
            reloadOnChange: false);
        var tierSource = configuration.Sources[^1];
        configuration.Sources.RemoveAt(configuration.Sources.Count - 1);

        var environmentPath = $"appsettings.{environmentName}.json";
        var isNamedProfile = !string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(environmentName, Environments.Staging, StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(environmentName, Environments.Production, StringComparison.OrdinalIgnoreCase);
        var lastJsonIndex = -1;
        for (var index = 0; index < configuration.Sources.Count; index++)
        {
            if (configuration.Sources[index] is not JsonConfigurationSource json)
            {
                continue;
            }

            // A named environment profile specializes the tier, not the other way around.
            if (isNamedProfile &&
                string.Equals(json.Path, environmentPath, StringComparison.OrdinalIgnoreCase))
            {
                configuration.Sources.Insert(index, tierSource);
                return;
            }

            lastJsonIndex = index;
        }

        var insertionIndex = configuration.Sources.Count;
        for (var index = lastJsonIndex + 1; index < configuration.Sources.Count; index++)
        {
            if (configuration.Sources[index] is EnvironmentVariablesConfigurationSource)
            {
                insertionIndex = index;
                break;
            }
        }

        configuration.Sources.Insert(insertionIndex, tierSource);
    }
}
