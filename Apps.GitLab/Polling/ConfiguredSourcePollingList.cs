using Apps.Gitlab;
using Apps.Gitlab.Models.Branch.Requests;
using Apps.Gitlab.Models.Respository.Requests;
using Apps.GitLab.Configuration;
using Apps.GitLab.Polling.Models;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Exceptions;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using Blackbird.Applications.SDK.Extensions.FileManagement.Interfaces;
using MonitorMode = Apps.GitLab.DataSourceHandlers.EnumHandlers.FilesToMonitorDataHandler;

namespace Apps.GitLab.Polling;

[PollingEventList("Configured source files")]
public class ConfiguredSourcePollingList : BaseInvocable
{
    private const int FlightLimit = 20;
    private static readonly TimeSpan Overlap = TimeSpan.FromHours(24);
    private static readonly TimeSpan ScanTimeLimit = TimeSpan.FromMinutes(5);

    private readonly BlackbirdGitlabClient _client;
    private readonly RepositoryConfigurationReader _reader;
    private readonly Func<DateTimeOffset> _utcNow;

    public ConfiguredSourcePollingList(InvocationContext context, IFileManagementClient fileManagement)
        : this(context, fileManagement, new BlackbirdGitlabClient(context.AuthenticationCredentialsProviders),
            () => DateTimeOffset.UtcNow)
    {
    }

    internal ConfiguredSourcePollingList(InvocationContext context, IFileManagementClient fileManagement,
        BlackbirdGitlabClient client, Func<DateTimeOffset> utcNow) : base(context)
    {
        _client = client;
        _utcNow = utcNow;
        _reader = new RepositoryConfigurationReader(client, fileManagement, Warn);
    }

    [PollingEvent("On source files modified across repositories",
        Description = "Starts one Flight per configuration entry when the selected source or target files change. Each entry can set a minimum polling interval. Actual checks may occur later.")]
    [MultipleEvents]
    public async Task<PollingEventResponse<ConfiguredSourcePollingMemory, List<ConfiguredSourcePollingOutput>>>
        OnSourceFilesModifiedAcrossRepos(
            PollingEventRequest<ConfiguredSourcePollingMemory> request,
            [PollingEventParameter] GetRepositoryRequest repository,
            [PollingEventParameter] GetBranchRequest branch,
            [PollingEventParameter] ConfigurationFileInput file)
    {
        var upper = _utcNow().ToUniversalTime();
        var filesToMonitor = string.IsNullOrWhiteSpace(file.FilesToMonitor) ? MonitorMode.Source : file.FilesToMonitor;
        if (filesToMonitor is not (MonitorMode.Source or MonitorMode.Target or MonitorMode.All))
            throw new PluginMisconfigurationException("Select Source files, Target files or All files in Files to monitor.");

        var messageTerms = file.CommitMessageMustContain?.Where(term => !string.IsNullOrWhiteSpace(term)).ToArray() ?? [];
        using var deadline = new CancellationTokenSource(ScanTimeLimit);
        var token = deadline.Token;
        var repositoryId = RepositoryConfigurationReader.ParseRepositoryId(repository.RepositoryId);
        var entries = await _reader.Read(repositoryId, branch.Name, file.FilePath, token);
        var previous = request.Memory;
        if (previous?.ConfigurationRepositoryId != repositoryId ||
            previous.ConfigurationBranch != branch.Name || previous.ConfigurationPath != file.FilePath)
            previous = null;

        var memory = new ConfiguredSourcePollingMemory
        {
            ConfigurationRepositoryId = repositoryId,
            ConfigurationBranch = branch.Name,
            ConfigurationPath = file.FilePath
        };
        var groups = entries.Where(entry => entry.Enabled).GroupBy(entry => entry.Key.RepositoryId);
        var dueByRepository = new Dictionary<int, List<(ConfiguredWatchMemory Watch, RepositoryConfiguration Entry)>>();
        foreach (var group in groups)
        {
            var oldRepository = previous?.Repositories.GetValueOrDefault(group.Key);
            var oldWatches = oldRepository?.Watches.ToDictionary(watch => (watch.Branch, watch.FileMask));
            var newRepository = new ConfiguredRepositoryMemory { LastCheckedUtc = oldRepository?.LastCheckedUtc };
            memory.Repositories.Add(group.Key, newRepository);
            var due = new List<(ConfiguredWatchMemory Watch, RepositoryConfiguration Entry)>();

            foreach (var entry in group)
            {
                var key = entry.Key;
                var oldWatch = oldWatches?.GetValueOrDefault((key.Branch, key.FileMask));
                var watch = CopyWatch(entry, oldWatch, upper);
                newRepository.Watches.Add(watch);
                if (IsDue(watch, entry.MinPollingIntervalMinutes, upper))
                    due.Add((watch, entry));
            }

            if (due.Count > 0)
                dueByRepository.Add(group.Key, due);
        }

        var flights = new List<ConfiguredSourcePollingOutput>();
        foreach (var (projectId, due) in dueByRepository
                     .OrderBy(pair => memory.Repositories[pair.Key].LastCheckedUtc).ThenBy(pair => pair.Key))
        {
            token.ThrowIfCancellationRequested();
            memory.Repositories[projectId].LastCheckedUtc = upper;
            string? repositoryName = null;
            var scan = new ConfiguredRepositoryScan(_client, projectId, upper,
                due.Min(item => ScanLowerBound(item.Watch)), messageTerms, Warn, token);
            foreach (var (watch, entry) in due.OrderBy(item => item.Watch.LastCheckedUtc)
                         .ThenBy(item => item.Watch.Branch, StringComparer.Ordinal)
                         .ThenBy(item => item.Watch.FileMask, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                watch.LastCheckedUtc = upper;

                try
                {
                    var paths = GetMonitoredPaths(entry, filesToMonitor);
                    var (pushes, completedEvents) = await GetMatchingPushes(scan, watch, upper, paths);
                    if (pushes.Count > 0)
                    {
                        repositoryName ??= await _reader.GetRepositoryNameWithNamespace(projectId, token);
                        if (repositoryName is null)
                            break;

                        foreach (var push in pushes)
                            push.RepositoryNameWithNamespace = repositoryName;

                        var output = new ConfiguredSourcePollingOutput
                        {
                            RepositoryNameWithNamespace = repositoryName,
                            FilePathsMatched = pushes.SelectMany(push => push.FilePathsMatched)
                                .Distinct(StringComparer.Ordinal)
                                .Order(StringComparer.Ordinal)
                                .ToArray(),
                            Pushes = pushes
                        };
                        await _reader.ToOutput(entry, output);
                        flights.Add(output);
                    }

                    watch.LastCompletedScanUtc = upper;
                    watch.RecentEvents = watch.RecentEvents.Concat(completedEvents)
                        .Where(item => item.Value >= upper - Overlap)
                        .ToDictionary();
                }
                catch (ConfiguredRepositoryUnavailableException)
                {
                    Warn($"Repository {projectId} was not found or is inaccessible. Check the connection's read permissions.");
                    break;
                }
                catch (PluginApplicationException exception)
                {
                    Warn($"Could not check '{watch.SourceFilePath}' on branch '{watch.Branch}' in repository {projectId}. {exception.Message}");
                    continue;
                }

                if (flights.Count == FlightLimit)
                    break;
            }

            if (flights.Count == FlightLimit)
                break;
        }

        token.ThrowIfCancellationRequested();
        return new PollingEventResponse<ConfiguredSourcePollingMemory, List<ConfiguredSourcePollingOutput>>
        {
            FlyBird = flights.Count != 0,
            Result = flights.Count != 0 ? flights : null!,
            Memory = memory
        };
    }

    private static ConfiguredWatchMemory CopyWatch(
        RepositoryConfiguration entry, ConfiguredWatchMemory? previous, DateTimeOffset upper)
    {
        if (previous is null || previous.SourceFilePath != entry.SourceFilePath || previous.ActiveSinceUtc > upper)
            return new ConfiguredWatchMemory
            {
                Branch = entry.Key.Branch,
                FileMask = entry.Key.FileMask,
                SourceFilePath = entry.SourceFilePath,
                ActiveSinceUtc = upper
            };

        return new ConfiguredWatchMemory
        {
            Branch = previous.Branch,
            FileMask = previous.FileMask,
            SourceFilePath = previous.SourceFilePath,
            ActiveSinceUtc = previous.ActiveSinceUtc,
            LastCheckedUtc = previous.LastCheckedUtc,
            LastCompletedScanUtc = previous.LastCompletedScanUtc,
            RecentEvents = new Dictionary<long, DateTimeOffset>(previous.RecentEvents)
        };
    }

    private static bool IsDue(ConfiguredWatchMemory watch, int? intervalMinutes, DateTimeOffset upper)
    {
        // Establish the baseline immediately, then measure the interval from the last successful scan.
        if (intervalMinutes is null || (watch.LastCompletedScanUtc is null && watch.ActiveSinceUtc == upper))
            return true;

        var lastScan = watch.LastCompletedScanUtc ?? watch.ActiveSinceUtc;
        return upper - lastScan >= TimeSpan.FromMinutes(intervalMinutes.Value);
    }

    private static DateTimeOffset ScanLowerBound(ConfiguredWatchMemory watch)
    {
        var overlapStart = watch.LastCompletedScanUtc.GetValueOrDefault(watch.ActiveSinceUtc) - Overlap;
        return overlapStart > watch.ActiveSinceUtc ? overlapStart : watch.ActiveSinceUtc;
    }

    private static HashSet<string> GetMonitoredPaths(RepositoryConfiguration entry, string filesToMonitor)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (filesToMonitor is MonitorMode.Source or MonitorMode.All)
            paths.Add(entry.SourceFilePath);

        if (filesToMonitor is MonitorMode.Target or MonitorMode.All)
            paths.UnionWith(entry.TargetLocales.Select(locale => RepositoryConfigurationReader.ResolveFilePath(entry.Key.FileMask, locale)));

        return paths;
    }

    private static async Task<(List<PushPollingOutput> Pushes, Dictionary<long, DateTimeOffset> CompletedEvents)>
        GetMatchingPushes(ConfiguredRepositoryScan scan, ConfiguredWatchMemory watch, DateTimeOffset upper,
            HashSet<string> monitoredPaths)
    {
        if (watch.ActiveSinceUtc >= upper)
            return ([], []);

        var pushes = new List<PushPollingOutput>();
        var completedEvents = new Dictionary<long, DateTimeOffset>();
        var lower = ScanLowerBound(watch);
        foreach (var push in await scan.GetPushEvents())
        {
            if (push.PushData?.Ref != watch.Branch || push.CreatedAt!.Value < lower ||
                push.CreatedAt.Value <= watch.ActiveSinceUtc || watch.RecentEvents.ContainsKey(push.Id))
                continue;

            var (matching, matchedPaths) = await scan.GetMatchingCommits(push, monitoredPaths);
            completedEvents.Add(push.Id, push.CreatedAt.Value);
            if (matching.Count == 0)
                continue;

            pushes.Add(new PushPollingOutput
            {
                RepositoryId = push.ProjectId,
                BranchName = watch.Branch,
                PushTime = push.CreatedAt.Value.UtcDateTime,
                PusherUserId = push.AuthorId!.Value,
                FilePathsMatched = matchedPaths.Order(StringComparer.Ordinal).ToList(),
                Commits = matching
            });
        }
        return (pushes, completedEvents);
    }

    private void Warn(string warning) => InvocationContext.Logger?.LogWarning("{0}", [warning]);
}
