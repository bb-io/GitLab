using Blackbird.Applications.Sdk.Common.Dictionaries;

namespace Apps.GitLab.DataSourceHandlers.EnumHandlers;

public class FilesToMonitorDataHandler : IStaticDataSourceHandler
{
    internal const string Source = "source";
    internal const string Target = "target";
    internal const string All = "all";

    public Dictionary<string, string> GetData() => new()
    {
        [Source] = "Source files",
        [Target] = "Target files",
        [All] = "All files"
    };
}
