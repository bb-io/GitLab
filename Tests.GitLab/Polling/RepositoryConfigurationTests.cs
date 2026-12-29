using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apps.Gitlab;
using Apps.Gitlab.DataSourceHandlers;
using Apps.Gitlab.Models.Branch.Requests;
using Apps.Gitlab.Models.Respository.Requests;
using Apps.GitLab.Actions;
using Apps.GitLab.Configuration;
using Apps.GitLab.Constants;
using Apps.GitLab.DataSourceHandlers.EnumHandlers;
using Apps.GitLab.Polling;
using Apps.GitLab.Polling.Models;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Actions;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Dictionaries;
using Blackbird.Applications.Sdk.Common.Exceptions;
using Blackbird.Applications.Sdk.Common.Files;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using Blackbird.Applications.SDK.Extensions.FileManagement.Interfaces;
using Blackbird.Applications.SDK.Extensions.FileManagement.Models.FileDataSourceItems;
using Tests.GitLab.Base;
using RepositoryPickerAttribute = Blackbird.Applications.Sdk.Common.Dynamic.DataSourceAttribute;

namespace Tests.GitLab.Polling;

[TestClass]
public class RepositoryConfigurationTests
{
    private const string Mask = "locales/[LOCALE].po";
    private static readonly GetRepositoryRequest ConfigRepository = new() { RepositoryId = "900" };
    private static readonly GetBranchRequest ConfigBranch = new() { Name = "main" };
    private static readonly ConfigurationFileInput ConfigFile = new() { FilePath = "settings/blackbird.json" };
    private static readonly ConfigurationRepositoryInput ActionRepository = new() { RepositoryId = ConfigRepository.RepositoryId };
    private static readonly ConfigurationBranchInput ActionBranch = new() { Name = ConfigBranch.Name };
    private static readonly ConfigurationPathInput ActionPath = new() { FilePath = ConfigFile.FilePath };
    private static readonly DateTimeOffset Baseline = GitLabTestData.ScanTime;
    private static readonly DateTimeOffset PushTime = Baseline.AddSeconds(30);

    [TestMethod]
    public async Task GetAndSearchUseRepositoryBranchAndMaskAndReturnNestedMetadata()
    {
        var fixture = new Fixture(
            Entry(101),
            Entry(101, mask: "locales/[LOCALE]/messages.po"),
            Entry(101, branch: "release", enabled: false),
            Entry(202));
        var actions = fixture.Actions;
        var results = await actions.Search(ActionRepository, ActionBranch, ActionPath, new());

        Assert.AreEqual(4, results.Configurations.Count);
        Assert.AreEqual("locales/en/messages.po", results.Configurations[1].SourceFilePath);
        Assert.AreEqual("release", results.Configurations[2].Branch);
        Assert.IsFalse(results.Configurations[2].Enabled);
        Assert.AreEqual(202, results.Configurations[3].RepositoryId);
        Assert.AreEqual(4, fixture.Files.Uploads.Count);
        Assert.AreEqual(1, fixture.RequestUris.Count);

        var get = await actions.Get(ActionRepository, ActionBranch, ActionPath, new()
        {
            SearchRepositoryId = "101", Branch = "release", FileMask = Mask
        });
        Assert.IsFalse(get.Enabled);
        Assert.AreEqual("team/101", get.RepositoryNameWithNamespace);
        CollectionAssert.AreEqual(new[] { "fr", "pt_BR" }, get.TargetLocales);
        Assert.AreEqual("application/json", fixture.Files.Uploads[get.Metadata.Name].ContentType);
        using var metadata = JsonDocument.Parse(fixture.Files.Uploads[get.Metadata.Name].Text);
        Assert.AreEqual("Localization Team", metadata.RootElement.GetProperty("workflow")[0]
            .GetProperty("department").GetString());

        var filters = new SearchRepositoryConfigurationsRequest();
        filters.SearchRepositoryId = "101";
        filters.Branch = "release";
        filters.FileMask = Mask;
        filters.SourceLocale = "en";
        filters.ContainsTargetLocale = "pt_BR";
        filters.ContainsMetadata = "PARTmen";
        var found = await actions.Search(ActionRepository, ActionBranch, ActionPath, filters);
        Assert.AreEqual("release", found.Configurations.Single().Branch);
        filters.ContainsMetadata = "tion team";
        Assert.AreEqual(1, (await actions.Search(ActionRepository, ActionBranch, ActionPath, filters)).Configurations.Count);
        filters.ContainsTargetLocale = "de";
        Assert.AreEqual(0, (await actions.Search(ActionRepository, ActionBranch, ActionPath, filters)).Configurations.Count);

        await Assert.ThrowsExactlyAsync<PluginMisconfigurationException>(() =>
            actions.Get(ActionRepository, ActionBranch, ActionPath, new()
            {
                SearchRepositoryId = "202", Branch = "release", FileMask = Mask
            }));
    }

    [TestMethod]
    public async Task BothConfigurationActionsFilterBySourceLocaleTargetLocaleAndMetadata()
    {
        var differentSource = Entry(101);
        differentSource["sourceLocale"] = "de";
        var differentTarget = Entry(202);
        differentTarget["targetLocales"] = new JsonArray("fr-CA", "pt_BR");
        var differentMetadata = Entry(303);
        differentMetadata["metadata"] = new JsonObject { ["department"] = "Content" };
        var fixture = new Fixture(differentSource, differentTarget, differentMetadata, Entry(404));
        var filters = new SearchRepositoryConfigurationsRequest
        {
            SourceLocale = "en",
            ContainsTargetLocale = "fr",
            ContainsMetadata = "IZATION TEAM"
        };

        var get = await fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath, filters);
        var search = await fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath, filters);

        Assert.AreEqual(404, get.RepositoryId);
        Assert.AreEqual(404, search.Configurations.Single().RepositoryId);
    }

    [TestMethod]
    [DataRow(nameof(RepositoryConfigurationActions.Get))]
    [DataRow(nameof(RepositoryConfigurationActions.Search))]
    public void ConfigurationActionsDeclareRequiredLocationBeforeOptionalFilters(string actionName)
    {
        var action = typeof(RepositoryConfigurationActions).GetMethod(actionName)!;
        var fields = action.GetParameters()
            .Where(parameter => parameter.IsDefined(typeof(ActionParameterAttribute)))
            .SelectMany(parameter => parameter.ParameterType.GetProperties())
            .ToArray();
        var responseFields = action.ReturnType.GetGenericArguments().Single().GetProperties();
        var fileInputs = fields[..3];
        var searchInputs = fields[3..];
        var nullability = new NullabilityInfoContext();

        string[] expectedKeys =
            ["RepositoryId", "Name", "FilePath", "SearchRepositoryId", "SearchRepositoryNameWithNamespace", "Branch", "FileMask", "SourceLocale", "ContainsTargetLocale", "ContainsMetadata"];
        CollectionAssert.AreEqual(expectedKeys, fields.Select(field => field.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "Configuration repository", "Configuration branch", "Configuration path" },
            fileInputs.Select(input => input.GetCustomAttribute<DisplayAttribute>()?.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "Search repository ID", "Search repository name with namespace", "Search branch", "Search file mask", "Source locale", "Contains target locale", "Contains metadata" },
            searchInputs.Select(input => input.GetCustomAttribute<DisplayAttribute>()?.Name).ToArray());
        Assert.AreEqual(typeof(string), searchInputs.Single(field => field.Name == "ContainsTargetLocale").PropertyType);
        Assert.AreEqual(fields.Length, fields.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.AreEqual(responseFields.Length, responseFields.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.AreEqual(typeof(RepositoryDataHandler), fileInputs[0].GetCustomAttribute<RepositoryPickerAttribute>()?.DataSourceHandler);
        Assert.AreEqual(typeof(RepositoryDataHandler), searchInputs[0].GetCustomAttribute<RepositoryPickerAttribute>()?.DataSourceHandler);
        Assert.IsTrue(fileInputs.All(input => nullability.Create(input).ReadState == NullabilityState.NotNull));
        Assert.IsTrue(searchInputs.All(input => nullability.Create(input).ReadState == NullabilityState.Nullable));

        var branchPicker = fileInputs[1].GetCustomAttribute<RepositoryPickerAttribute>()!.DataSourceHandler;
        var filePicker = fileInputs[2].GetCustomAttribute<FileDataSourceAttribute>()!.FileDataSourceHandler;
        CollectionAssert.AreEqual(new[] { "RepositoryId" }, GetPickerDependencyKeys(branchPicker));
        CollectionAssert.AreEqual(new[] { "RepositoryId", "Name" }, GetPickerDependencyKeys(filePicker));
    }

    [TestMethod]
    public void ConfigurationPollingEventDeclaresOptionalFiltersAfterRequiredLocation()
    {
        var handler = typeof(ConfiguredSourcePollingList).GetMethod(nameof(ConfiguredSourcePollingList.OnSourceFilesModifiedAcrossRepos))!;
        var fields = handler.GetParameters()
            .Where(parameter => parameter.IsDefined(typeof(PollingEventParameterAttribute)))
            .SelectMany(parameter => parameter.ParameterType.GetProperties())
            .ToArray();
        var nullability = new NullabilityInfoContext();

        CollectionAssert.AreEqual(new[] { "RepositoryId", "Name", "FilePath", "FilesToMonitor", "CommitMessageMustContain" },
            fields.Select(field => field.Name).ToArray());
        Assert.IsTrue(fields.Take(3).All(field => nullability.Create(field).ReadState == NullabilityState.NotNull));
        Assert.IsTrue(fields.Skip(3).All(field => nullability.Create(field).ReadState == NullabilityState.Nullable));
        Assert.AreEqual(typeof(string[]), fields[4].PropertyType);
        var dropdown = fields[3].CustomAttributes.Single(attribute => attribute.AttributeType == typeof(StaticDataSourceAttribute));
        Assert.AreEqual(typeof(FilesToMonitorDataHandler), dropdown.ConstructorArguments.Single().Value);
        CollectionAssert.AreEquivalent(new[] { "source", "target", "all" }, new FilesToMonitorDataHandler().GetData().Keys.ToArray());
    }

    private static string[] GetPickerDependencyKeys(Type picker) => picker.GetConstructors().Single().GetParameters()
        .Where(parameter => parameter.IsDefined(typeof(ActionParameterAttribute)))
        .SelectMany(parameter => parameter.ParameterType.GetProperties())
        .Select(property => property.Name)
        .ToArray();

    [TestMethod]
    public void AllGitLabActionsHaveUniqueMethodNames()
    {
        var duplicates = typeof(RepositoryConfigurationActions).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.IsDefined(typeof(ActionAttribute)))
            .GroupBy(method => method.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();

        Assert.AreEqual(0, duplicates.Length, string.Join(", ", duplicates));
    }

    [TestMethod]
    public async Task GetResolvesNestedRepositoryPathOnce()
    {
        var fixture = new Fixture(Entry(101), Entry(202));
        fixture.Route = (_, path) => path == "/projects/team/sub/site"
            ? Json(new { id = 202, path_with_namespace = "team/sub/site" }) : null;

        var result = await fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath,
            new() { SearchRepositoryNameWithNamespace = "team/sub/site" });

        Assert.AreEqual(202, result.RepositoryId);
        Assert.AreEqual("team/sub/site", result.RepositoryNameWithNamespace);
        Assert.AreEqual(2, fixture.RequestUris.Count);
        StringAssert.Contains(fixture.RequestUris.Last().AbsolutePath, "team%2Fsub%2Fsite");
    }

    [TestMethod]
    public async Task SearchResolvesPathOnceForAllMatchingBranches()
    {
        var fixture = new Fixture(Entry(101), Entry(202), Entry(202, branch: "release"));
        fixture.Route = (_, path) => path == "/projects/team/site"
            ? Json(new { id = 202, path_with_namespace = "team/site" }) : null;

        var result = await fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath,
            new() { SearchRepositoryNameWithNamespace = "team/site" });

        CollectionAssert.AreEquivalent(new[] { "main", "release" }, result.Configurations.Select(x => x.Branch).ToArray());
        Assert.IsTrue(result.Configurations.All(x => x.RepositoryId == 202));
        Assert.AreEqual(2, fixture.RequestUris.Count);
    }

    [TestMethod]
    public async Task GetRejectsConflictingRepositoryFilters()
    {
        var fixture = new Fixture(Entry(101), Entry(202));
        fixture.Route = (_, _) => Json(new { id = 202, path_with_namespace = "team/site" });

        var error = await Assert.ThrowsExactlyAsync<PluginMisconfigurationException>(() =>
            fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath,
                new() { SearchRepositoryId = "101", SearchRepositoryNameWithNamespace = "team/site" }));

        StringAssert.Contains(error.Message, "different repositories");
    }

    [TestMethod]
    public async Task GetUsesSelectedBranchAndReturnsTheOnlyMatchForPartialSearch()
    {
        var fixture = new Fixture(Entry(101), Entry(202));

        var result = await fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath, new() { SearchRepositoryId = "202" });

        Assert.AreEqual(202, result.RepositoryId);
        Assert.AreEqual("team/202", result.RepositoryNameWithNamespace);
        Assert.AreEqual("?ref=main", fixture.RequestUris.First().Query);
        CollectionAssert.AreEqual(new[] { "/projects/900/repository/files/settings/blackbird.json/raw", "/projects/202" },
            fixture.RequestPaths);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.NotFound)]
    [DataRow(HttpStatusCode.Forbidden)]
    public async Task GetStillReturnsConfigurationWhenSourceRepositoryIsUnavailable(HttpStatusCode status)
    {
        var fixture = new Fixture(Entry(101));
        fixture.Route = (_, path) => path == "/projects/101" ? GitLabTestData.Json("{}", status) : null;

        var result = await fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath, new());

        Assert.AreEqual(101, result.RepositoryId);
        Assert.IsNull(result.RepositoryNameWithNamespace);
        StringAssert.Contains(fixture.Warnings.Single(), "101");
    }

    [TestMethod]
    public async Task GetWithoutSearchFieldsRejectsMultipleMatches()
    {
        var fixture = new Fixture(Entry(101), Entry(202));

        var exception = await Assert.ThrowsExactlyAsync<PluginMisconfigurationException>(() =>
            fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath, new()));

        StringAssert.Contains(exception.Message, "Multiple configurations match");
        Assert.AreEqual(1, fixture.RequestUris.Count);
        Assert.AreEqual(0, fixture.Files.Uploads.Count);
    }

    [TestMethod]
    [DataRow("repository", "Repository ID")]
    [DataRow("branch", "configuration file branch")]
    [DataRow("path", "configuration file path")]
    public async Task GetRequiresEachConfigurationLocationField(string missingField, string expectedMessage)
    {
        var fixture = new Fixture(Entry(101));
        var repository = missingField == "repository" ? new ConfigurationRepositoryInput() : ActionRepository;
        var branch = missingField == "branch" ? new ConfigurationBranchInput() : ActionBranch;
        var path = missingField == "path" ? new ConfigurationPathInput() : ActionPath;

        var exception = await Assert.ThrowsExactlyAsync<PluginMisconfigurationException>(() =>
            fixture.Actions.Get(repository, branch, path, new()));

        StringAssert.Contains(exception.Message, expectedMessage);
        Assert.AreEqual(0, fixture.RequestPaths.Count);
    }

    [TestMethod]
    public async Task InvalidEntriesWarnAndEveryOccurrenceOfADuplicateIsSkipped()
    {
        var first = Entry(101);
        var second = Entry(101);
        second["repositoryId"] = "101";
        second.Remove("enabled");
        var invalidBranch = Entry(201, branch: " \t");
        var invalidSource = Entry(202);
        invalidSource["sourceLocale"] = null;
        var invalidTargets = new[] { "[]", "[\"\"]", "[\"fr\",\"  \"]", "[null]", "[123]", "\"fr\"" }
            .Select((value, index) =>
            {
                var entry = Entry(300 + index);
                entry["targetLocales"] = JsonNode.Parse(value);
                return entry;
            }).ToArray();
        var invalidMetadata = Entry(401);
        invalidMetadata["metadata"] = new JsonArray();
        var invalidMask = Entry(402, mask: "locales/[locale].po");
        var valid = Entry(403);
        valid["sourceLocale"] = "English US";
        var fixture = new Fixture([first, second, invalidBranch, invalidSource, ..invalidTargets,
            invalidMetadata, invalidMask, valid]);

        var found = await fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath, new());

        Assert.AreEqual(403, found.Configurations.Single().RepositoryId);
        Assert.AreEqual("locales/English US.po", found.Configurations.Single().SourceFilePath);
        Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains("duplicate configuration entries 1, 2")));
        foreach (var field in new[] { "enabled", "branch", "sourceLocale", "metadata", "fileMask" })
            Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains($"'{field}'")), field);
        Assert.AreEqual(invalidTargets.Length, fixture.Warnings.Count(warning => warning.Contains("'targetLocales'")));
    }

    [TestMethod]
    public async Task ConfigurationActionsReturnOptionalPollingIntervalAndSkipInvalidValues()
    {
        var valid = Entry(101);
        valid["minPollingIntervalMinutes"] = 360;
        var invalid = new[] { "0", "-1", "1.5", "\"60\"", "null", "true", "2147483648" }
            .Select((value, index) =>
            {
                var entry = Entry(300 + index);
                entry["minPollingIntervalMinutes"] = JsonNode.Parse(value);
                return entry;
            }).ToArray();
        var fixture = new Fixture([valid, Entry(202), ..invalid]);

        var found = await fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath, new());

        Assert.HasCount(2, found.Configurations);
        Assert.AreEqual(360, found.Configurations[0].MinPollingIntervalMinutes);
        Assert.IsNull(found.Configurations[1].MinPollingIntervalMinutes);
        Assert.AreEqual(invalid.Length, fixture.Warnings.Count(warning => warning.Contains("'minPollingIntervalMinutes'")));
        var result = await fixture.Actions.Get(ActionRepository, ActionBranch, ActionPath, new() { SearchRepositoryId = "101" });
        Assert.AreEqual(360, result.MinPollingIntervalMinutes);
    }

    [TestMethod]
    public async Task SearchAcceptsDeepNestedMetadataAndFindsItsScalarValue()
    {
        var entry = Entry(101).ToJsonString();
        var metadata = string.Concat(Enumerable.Repeat("{\"nested\":", 80)) +
            "\"three language groups\"" + new string('}', 80);
        var entryWithNestedMetadata = entry[..entry.IndexOf("\"metadata\":", StringComparison.Ordinal)] +
            "\"metadata\":" + metadata + "}";
        var fixture = new Fixture
        {
            ConfigurationOverride = GitLabTestData.Json("[" + entryWithNestedMetadata + "]")
        };

        var result = await fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath,
            new() { ContainsMetadata = "LANGUAGE GROUP" });

        Assert.AreEqual(metadata, fixture.Files.Uploads[result.Configurations.Single().Metadata.Name].Text);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.OK)]
    [DataRow("[", HttpStatusCode.OK)]
    [DataRow("", HttpStatusCode.NotFound)]
    [DataRow("", HttpStatusCode.Forbidden)]
    public async Task UnreadableOrMalformedConfigurationFailsTheRead(string content, HttpStatusCode status)
    {
        var fixture = new Fixture { ConfigurationOverride = GitLabTestData.Json(content, status) };

        await Assert.ThrowsExactlyAsync<PluginMisconfigurationException>(() =>
            fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath, new()));
        Assert.AreEqual(0, fixture.Files.Uploads.Count);
    }

    [TestMethod]
    public async Task QuietPollOnlyRequestsEventsOncePerDueRepositoryAcrossBranchesAndMasks()
    {
        const string config = "/projects/900/repository/files/settings/blackbird.json/raw";
        var delayed = Entry(303);
        delayed["minPollingIntervalMinutes"] = 60;
        var fixture = new Fixture(Entry(101), Entry(101, branch: "release"), Entry(101, mask: "other/[LOCALE].po"),
            Entry(202), delayed, Entry(404, enabled: false));
        fixture.Route = (_, path) => path.EndsWith("/events") ? Json(Array.Empty<object>()) : null;

        var baseline = await fixture.Poll();
        Assert.IsFalse(baseline.FlyBird);
        CollectionAssert.AreEqual(new[] { config }, fixture.RequestPaths);

        fixture.Now = Baseline.AddMinutes(1);
        var quiet = await fixture.Poll(baseline.Memory);

        Assert.IsFalse(quiet.FlyBird);
        Assert.IsNull(quiet.Result);
        CollectionAssert.AreEqual(new[] { config, "/projects/101/events", "/projects/202/events" },
            fixture.RequestPaths.Skip(1).ToArray());
        Assert.IsTrue(quiet.Memory!.Repositories[101].Watches.All(w => w.LastCompletedScanUtc == fixture.Now));
        Assert.AreEqual(Baseline, quiet.Memory.Repositories[303].Watches.Single().LastCompletedScanUtc);
        Assert.AreEqual(0, fixture.Warnings.Count);
    }

    [TestMethod]
    public async Task UnrelatedAndAlreadyProcessedPushesDoNotRequestRepositoryDetails()
    {
        var fixture = new Fixture(Entry(101, branch: "release"), Entry(202, mask: "other/[LOCALE].po"));
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);
        var first = await fixture.Poll(baseline.Memory);

        Assert.IsFalse(first.FlyBird);
        CollectionAssert.AreEqual(new[] { "/projects/101/events", "/projects/202/events",
            "/projects/202/repository/compare", "/projects/202/repository/commits/edit/diff" },
            fixture.RequestPaths.Skip(2).ToArray());
        var count = fixture.RequestPaths.Count;
        fixture.Now = Baseline.AddMinutes(2);
        var second = await fixture.Poll(first.Memory);

        Assert.IsFalse(second.FlyBird);
        CollectionAssert.AreEqual(new[] { "/projects/900/repository/files/settings/blackbird.json/raw",
            "/projects/101/events", "/projects/202/events" }, fixture.RequestPaths.Skip(count).ToArray());
    }

    [TestMethod]
    public async Task PollWarnsAboutUnavailableResourcesAndContinuesWithEnabledRepositories()
    {
        var fixture = new Fixture(Entry(101), Entry(101, branch: "release"), Entry(102), Entry(106), Entry(107));
        fixture.Route = (_, path) => path switch
        {
            "/projects/101/events" => GitLabTestData.Json("{}", HttpStatusCode.NotFound),
            "/projects/102" => GitLabTestData.Json("{}", HttpStatusCode.Forbidden),
            "/projects/106/events" => GitLabTestData.Json("{}", HttpStatusCode.Forbidden),
            _ => null
        };
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);

        var next = await fixture.Poll(baseline.Memory);

        Assert.IsFalse(baseline.FlyBird);
        Assert.IsNotNull(next.Result);
        Assert.IsNotNull(next.Memory);
        Assert.AreEqual(107, next.Result.Single().RepositoryId);
        Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains("Repository 101 was not found or is inaccessible")));
        Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains("No read permission for repository 102")));
        Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains("Repository 106 was not found or is inaccessible")));
        Assert.AreEqual(3, fixture.Warnings.Count);
        Assert.AreEqual(1, fixture.RequestPaths.Count(path => path == "/projects/101/events"));
        Assert.AreEqual(Baseline, next.Memory.Repositories[102].Watches.Single().LastCompletedScanUtc);
        Assert.AreEqual(fixture.Now, next.Memory.Repositories[106].LastCheckedUtc);
        Assert.AreEqual(Baseline, next.Memory.Repositories[106].Watches.Single().LastCompletedScanUtc);
    }

    [TestMethod]
    public async Task PollReturnsOneFlightPerWatchWithOnlyTheCommitsThatEditedItsExactPath()
    {
        var fixture = new Fixture(Entry(101), Entry(101, mask: "alternate/[LOCALE].po"));
        fixture.Route = (_, path) => path switch
        {
            "/projects/101/repository/compare" => Json(new
            {
                commits = new[] { "edit-one", "unrelated", "edit-two", "created", "deleted", "renamed" }
                    .Select(id => new { id, message = id })
            }),
            "/projects/101/repository/commits/edit-one/diff" => Json(new[] { Diff("locales/en.po"), Diff("alternate/en.po") }),
            "/projects/101/repository/commits/edit-two/diff" => Json(new[] { Diff("locales/en.po") }),
            "/projects/101/repository/commits/unrelated/diff" => Json(new[] { Diff("locales/EN.po"), Diff("sub/locales/en.po") }),
            "/projects/101/repository/commits/created/diff" => Json(new[] { Diff("locales/en.po", added: true) }),
            "/projects/101/repository/commits/deleted/diff" => Json(new[] { Diff("locales/en.po", deleted: true) }),
            "/projects/101/repository/commits/renamed/diff" => Json(new[] { Diff("locales/en.po", renamed: true) }),
            _ => null
        };
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);

        var next = await fixture.Poll(baseline.Memory);

        Assert.IsTrue(next.FlyBird);
        Assert.IsNotNull(next.Result);
        Assert.AreEqual(2, next.Result.Count);
        Assert.AreEqual(1, fixture.RequestPaths.Count(path => path == "/projects/101/events"));
        Assert.AreEqual(1, fixture.RequestPaths.Count(path => path == "/projects/101"));
        Assert.IsTrue(next.Result.All(flight => flight.RepositoryNameWithNamespace == "team/101" &&
            flight.Pushes.Single().RepositoryNameWithNamespace == "team/101"));
        foreach (var flight in next.Result)
            Assert.AreEqual(flight.SourceFilePath, flight.FilePathsMatched.Single());
        CollectionAssert.AreEqual(new[] { "edit-one", "edit-two" }, next.Result.Single(result => result.FileMask == Mask)
            .Pushes.Single().Commits.Select(commit => commit.Hash).ToArray());
        Assert.AreEqual("edit-one", next.Result.Single(result => result.FileMask != Mask)
            .Pushes.Single().Commits.Single().Hash);
        Assert.AreEqual(1, fixture.RequestPaths.Count(path => path.EndsWith("/compare")));
        Assert.AreEqual(1, fixture.RequestPaths.Count(path => path.EndsWith("/edit-one/diff")));
        var method = typeof(ConfiguredSourcePollingList).GetMethod(nameof(ConfiguredSourcePollingList.OnSourceFilesModifiedAcrossRepos))!;
        Assert.IsTrue(method.IsDefined(typeof(MultipleEventsAttribute), false));
    }

    [TestMethod]
    public async Task InvalidFilesToMonitorFailsBeforeScanning()
    {
        var fixture = new Fixture(Entry(101)) { FilesToMonitor = "unsupported" };
        await Assert.ThrowsExactlyAsync<PluginMisconfigurationException>(() => fixture.Poll());
        Assert.IsEmpty(fixture.RequestPaths);
    }

    [TestMethod]
    [DataRow(null, "en", true)]
    [DataRow(null, "fr", false)]
    [DataRow("", "en", true)]
    [DataRow("source", "fr", false)]
    [DataRow("source", "en", true)]
    [DataRow("target", "en", false)]
    [DataRow("target", "fr", true)]
    [DataRow("all", "en", true)]
    [DataRow("all", "pt_BR", true)]
    [DataRow("all", "de", false)]
    public async Task PollMatchesOnlySelectedConfiguredLocales(string? mode, string locale, bool shouldFly)
    {
        var fixture = new Fixture(Entry(101, mask: "[LOCALE]/messages.[LOCALE].po")) { FilesToMonitor = mode };
        var path = $"{locale}/messages.{locale}.po";
        fixture.Route = (_, url) => url.EndsWith("/diff") ? Json(new[] { Diff(path) }) : null;
        var baseline = await fixture.Poll();
        Assert.IsFalse(baseline.FlyBird);
        Assert.IsNull(baseline.Result);

        fixture.Now = Baseline.AddMinutes(1);
        var next = await fixture.Poll(baseline.Memory);
        Assert.AreEqual(shouldFly, next.FlyBird);
        if (shouldFly)
        {
            var flight = next.Result!.Single();
            Assert.AreEqual(path, flight.FilePathsMatched.Single());
            Assert.AreEqual(path, flight.Pushes.Single().FilePathsMatched.Single());
        }
        else
            Assert.IsNull(next.Result);
    }

    [TestMethod]
    public async Task CommitMessageFilterMatchesAnyLiteralIgnoringCaseAndOnlyReturnsFilesFromMatchingCommits()
    {
        var fixture = new Fixture(Entry(101))
        {
            FilesToMonitor = "all",
            CommitMessageMustContain = ["unused", "[L10N]", "sync translations", ""],
            Route = (_, path) => path switch
            {
                "/projects/101/repository/compare" => Json(new
                {
                    commits = new[]
                    {
                        new { id = "fr", message = "Update [l10n] French" },
                        new { id = "pt", message = "Portuguese\n\nSYNC Translations from review" },
                        new { id = "source", message = "Update L10N source" },
                        new { id = "other", message = "[L10N] docs" }
                    }
                }),
                "/projects/101/repository/commits/fr/diff" => Json(new[] { Diff("locales/fr.po") }),
                "/projects/101/repository/commits/pt/diff" => Json(new[] { Diff("locales/pt_BR.po") }),
                "/projects/101/repository/commits/other/diff" => Json(new[] { Diff("README.md") }),
                _ => null
            }
        };
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);

        var next = await fixture.Poll(baseline.Memory);

        Assert.IsTrue(next.FlyBird);
        var flight = next.Result!.Single();
        var push = flight.Pushes.Single();
        CollectionAssert.AreEqual(new[] { "fr", "pt" }, push.Commits.Select(commit => commit.Hash).ToArray());
        CollectionAssert.AreEqual(new[] { "locales/fr.po", "locales/pt_BR.po" }, flight.FilePathsMatched);
        CollectionAssert.AreEqual(flight.FilePathsMatched, push.FilePathsMatched.ToArray());
        Assert.IsFalse(fixture.RequestPaths.Any(path => path.EndsWith("/source/diff")));
    }

    [TestMethod]
    public async Task RejectedCommitMessagesSkipDiffsAndDoNotReplayThePush()
    {
        var fixture = new Fixture(Entry(101)) { CommitMessageMustContain = ["translation", "release", "  "] };
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);
        var next = await fixture.Poll(baseline.Memory);
        Assert.IsFalse(next.FlyBird);
        Assert.IsNull(next.Result);

        fixture.Now = Baseline.AddMinutes(2);
        var repeated = await fixture.Poll(next.Memory);
        Assert.IsFalse(repeated.FlyBird);
        Assert.AreEqual(1, fixture.CompareRequestCount);
        Assert.IsFalse(fixture.RequestPaths.Any(path => path.EndsWith("/diff")));
    }

    [TestMethod]
    public async Task EmptyOrBlankCommitMessageFiltersIncludeAllCommits()
    {
        foreach (var terms in new[] { Array.Empty<string>(), new[] { "", "  " } })
        {
            var fixture = new Fixture(Entry(101)) { CommitMessageMustContain = terms };
            var baseline = await fixture.Poll();
            fixture.Now = Baseline.AddMinutes(1);
            var next = await fixture.Poll(baseline.Memory);
            Assert.IsTrue(next.FlyBird);
            Assert.AreEqual("edit", next.Result!.Single().Pushes.Single().Commits.Single().Hash);
        }
    }

    [TestMethod]
    [DataRow("target")]
    [DataRow("all")]
    public async Task MultipleTargetChangesAcrossPushesReturnDistinctPathsPerFlightAndPerPush(string mode)
    {
        var fixture = new Fixture(Entry(101)) { FilesToMonitor = mode };
        var comparisons = 0;
        fixture.Route = (_, path) => path switch
        {
            "/projects/101/events" => Json(new[] { Push(101, 10, "main"), Push(101, 20, "main", PushTime.AddSeconds(5)) }),
            "/projects/101/repository/compare" => Json(new
            {
                commits = (++comparisons == 1 ? new[] { "mixed", "source", "other", "repeat" } : new[] { "earlier" })
                    .Select(id => new { id })
            }),
            "/projects/101/repository/commits/mixed/diff" => Json(new[] { Diff("locales/fr.po"), Diff("locales/en.po") }),
            "/projects/101/repository/commits/source/diff" => Json(new[] { Diff("locales/en.po") }),
            "/projects/101/repository/commits/other/diff" => Json(new[] { Diff("locales/de.po"), Diff("locales/FR.po"),
                Diff("locales/fr.po", added: true), Diff("locales/pt_BR.po", deleted: true), Diff("locales/fr.po", renamed: true) }),
            "/projects/101/repository/commits/repeat/diff" => Json(new[] { Diff("locales/fr.po") }),
            "/projects/101/repository/commits/earlier/diff" => Json(new[] { Diff("locales/pt_BR.po"), Diff("locales/fr.po") }),
            _ => null
        };
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);

        var next = await fixture.Poll(baseline.Memory);

        Assert.IsTrue(next.FlyBird);
        var flight = next.Result!.Single();
        Assert.AreEqual("locales/en.po", flight.SourceFilePath);
        CollectionAssert.AreEqual(mode == "all" ? new[] { "locales/en.po", "locales/fr.po", "locales/pt_BR.po" }
            : new[] { "locales/fr.po", "locales/pt_BR.po" }, flight.FilePathsMatched);
        Assert.AreEqual(2, flight.Pushes.Count);
        var latest = flight.Pushes[0];
        CollectionAssert.AreEquivalent(mode == "all" ? new[] { "locales/en.po", "locales/fr.po" }
            : new[] { "locales/fr.po" }, latest.FilePathsMatched.ToArray());
        CollectionAssert.AreEqual(mode == "all" ? new[] { "mixed", "source", "repeat" } : new[] { "mixed", "repeat" },
            latest.Commits.Select(commit => commit.Hash).ToArray());
        CollectionAssert.AreEquivalent(new[] { "locales/fr.po", "locales/pt_BR.po" }, flight.Pushes[1].FilePathsMatched.ToArray());

        fixture.Now = Baseline.AddMinutes(2);
        var repeated = await fixture.Poll(next.Memory);
        Assert.IsFalse(repeated.FlyBird);
        Assert.IsNull(repeated.Result);
        Assert.AreEqual(2, fixture.CompareRequestCount);
    }

    [TestMethod]
    public async Task CustomIntervalBatchesPushesInOneFlightWithoutAdvancingSkippedScans()
    {
        var entry = Entry(101);
        entry["minPollingIntervalMinutes"] = 360;
        var fixture = new Fixture(entry);
        fixture.Route = (_, path) => path == "/projects/101/events"
            ? Json(new[] { Push(101, 10, "main"), Push(101, 20, "main", Baseline.AddHours(5)) })
            : null;
        var baseline = await fixture.Poll();
        Assert.IsFalse(baseline.FlyBird);
        var savedMemory = JsonSerializer.Serialize(baseline.Memory);
        var requestCount = fixture.RequestPaths.Count;

        fixture.Now = Baseline.AddMinutes(355);
        var skipped = await fixture.Poll(baseline.Memory);

        Assert.IsFalse(skipped.FlyBird);
        Assert.IsNull(skipped.Result);
        Assert.AreEqual(savedMemory, JsonSerializer.Serialize(skipped.Memory));
        Assert.AreEqual(requestCount + 1, fixture.RequestPaths.Count);
        Assert.AreEqual("/projects/900/repository/files/settings/blackbird.json/raw", fixture.RequestPaths.Last());

        fixture.Now = Baseline.AddHours(6);
        var due = await fixture.Poll(skipped.Memory);

        Assert.IsTrue(due.FlyBird);
        Assert.IsNotNull(due.Result);
        var flight = due.Result.Single();
        Assert.AreEqual(360, flight.MinPollingIntervalMinutes);
        CollectionAssert.AreEqual(new[] { Baseline.AddHours(5).UtcDateTime, PushTime.UtcDateTime },
            flight.Pushes.Select(push => push.PushTime).ToArray());

        fixture.Now = Baseline.AddHours(6).AddMinutes(5);
        var waiting = await fixture.Poll(due.Memory);
        Assert.AreEqual(1, fixture.RequestPaths.Count(path => path == "/projects/101/events"));

        fixture.Now = Baseline.AddHours(12);
        var empty = await fixture.Poll(waiting.Memory);
        Assert.IsFalse(empty.FlyBird);
        Assert.AreEqual(fixture.Now, empty.Memory!.Repositories[101].Watches.Single().LastCompletedScanUtc);
        Assert.AreEqual(2, fixture.CompareRequestCount);
    }

    [TestMethod]
    public async Task ChangingIntervalPreservesPendingPushesAndOtherMasksUseTheBirdSchedule()
    {
        var entry = Entry(101);
        entry["minPollingIntervalMinutes"] = 60;
        var fixture = new Fixture(entry, Entry(101, mask: "alternate/[LOCALE].po"));
        fixture.Route = (_, path) => path.EndsWith("/diff")
            ? Json(new[] { Diff("locales/en.po"), Diff("alternate/en.po") })
            : null;
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(5);
        var first = await fixture.Poll(baseline.Memory);
        Assert.AreEqual("alternate/en.po", first.Result!.Single().SourceFilePath);
        Assert.AreEqual(Baseline, first.Memory!.Repositories[101].Watches.Single(w => w.FileMask == Mask).LastCheckedUtc);

        entry["minPollingIntervalMinutes"] = 8;
        fixture.Now = Baseline.AddMinutes(10);
        var second = await fixture.Poll(first.Memory);
        Assert.AreEqual("locales/en.po", second.Result!.Single().SourceFilePath);

        entry.Remove("minPollingIntervalMinutes");
        fixture.Now = Baseline.AddMinutes(15);
        var third = await fixture.Poll(second.Memory);
        Assert.IsFalse(third.FlyBird);
        Assert.IsTrue(third.Memory!.Repositories[101].Watches.All(watch => watch.LastCompletedScanUtc == fixture.Now));
    }

    [TestMethod]
    public async Task FailedScheduledScanRetriesOnNextBirdPoll()
    {
        var entry = Entry(101);
        entry["minPollingIntervalMinutes"] = 60;
        var fixture = new Fixture(entry);
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddHours(1);
        fixture.Files.UploadFailure = new PluginApplicationException("Metadata storage is unavailable.");
        var failed = await fixture.Poll(baseline.Memory);
        Assert.IsFalse(failed.FlyBird);

        fixture.Files.UploadFailure = null;
        fixture.Now = fixture.Now.AddMinutes(5);
        var retry = await fixture.Poll(failed.Memory);
        Assert.AreEqual(101, retry.Result!.Single().RepositoryId);
    }

    [TestMethod]
    public async Task FlightLimitStopsChecksAndOldestRepositoryResumesFromSerializedMemory()
    {
        var masks = Enumerable.Range(1, 21).Select(number => $"files/{number:D2}-[LOCALE].po").ToArray();
        var fixture = new Fixture([..masks.Select(mask => Entry(101, mask: mask)), Entry(202)]);
        fixture.Route = (_, path) => path == "/projects/101/repository/commits/edit/diff"
            ? Json(masks.Select(mask => Diff(mask.Replace("[LOCALE]", "en", StringComparison.Ordinal))))
            : null;
        var baseline = await fixture.Poll();
        var countBeforeFirstScan = fixture.RequestPaths.Count;
        fixture.Now = Baseline.AddMinutes(1);

        var first = await fixture.Poll(baseline.Memory);

        Assert.IsNotNull(first.Result);
        Assert.IsNotNull(first.Memory);
        Assert.AreEqual(20, first.Result.Count);
        Assert.IsTrue(first.Result.All(result => result.RepositoryId == 101));
        var firstRequests = fixture.RequestPaths.Skip(countBeforeFirstScan).ToList();
        Assert.IsFalse(firstRequests.Any(path => path.StartsWith("/projects/202")));
        Assert.IsFalse(firstRequests.Any(path => path.EndsWith("/21-en.po")));
        Assert.AreEqual(Baseline, first.Memory.Repositories[202].LastCheckedUtc);
        Assert.AreEqual(Baseline, first.Memory.Repositories[101].Watches.Single(watch => watch.FileMask == masks[^1]).LastCompletedScanUtc);
        var countBeforeSecondScan = fixture.RequestPaths.Count;
        fixture.Now = Baseline.AddMinutes(2);
        var persisted = JsonSerializer.Deserialize<ConfiguredSourcePollingMemory>(JsonSerializer.Serialize(first.Memory))!;

        var second = await fixture.Poll(persisted);

        Assert.IsNotNull(second.Result);
        CollectionAssert.AreEqual(new[] { 202, 101 }, second.Result.Select(result => result.RepositoryId).ToArray());
        CollectionAssert.AreEqual(new[] { "team/202", "team/101" },
            second.Result.Select(result => result.RepositoryNameWithNamespace).ToArray());
        Assert.IsTrue(second.Result.All(result => result.Pushes.All(push =>
            push.RepositoryNameWithNamespace == result.RepositoryNameWithNamespace)));
        Assert.AreEqual(masks[^1], second.Result[1].FileMask);
        CollectionAssert.AreEqual(new[] { "/projects/202", "/projects/101" }, fixture.RequestPaths
            .Skip(countBeforeSecondScan).Where(path => path is "/projects/101" or "/projects/202").ToArray());
        fixture.Now = Baseline.AddMinutes(3);
        Assert.IsFalse((await fixture.Poll(second.Memory)).FlyBird);
    }

    [TestMethod]
    public async Task MetadataUploadFailureFailsTheCallAndLeavesThePreviousPollRetryable()
    {
        var fixture = new Fixture(Entry(101));
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);
        fixture.Files.UploadFailure = new IOException("Metadata storage is unavailable.");
        var beforeFailure = JsonSerializer.Serialize(baseline.Memory);

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Poll(baseline.Memory));
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            fixture.Actions.Search(ActionRepository, ActionBranch, ActionPath, new()));
        Assert.AreEqual(beforeFailure, JsonSerializer.Serialize(baseline.Memory));

        fixture.Files.UploadFailure = null;
        var retried = await fixture.Poll(baseline.Memory);
        Assert.IsNotNull(retried.Result);
        Assert.AreEqual(101, retried.Result.Single().RepositoryId);
    }

    [TestMethod]
    public async Task ARepositoryAccessFailurePartwayThroughAWatchKeepsEarlierPushesRetryable()
    {
        var fixture = new Fixture(Entry(101), Entry(202));
        var unavailable = true;
        fixture.Route = (_, path) => path switch
        {
            "/projects/101/events" => Json(new[] { Push(101, 20, "main"), Push(101, 10, "main") }),
            "/projects/101/repository/compare" => fixture.CompareRequestCount % 2 == 0 && unavailable
                ? GitLabTestData.Json("{}", HttpStatusCode.Forbidden)
                : Json(new { commits = new[] { new { id = "edit" } } }),
            _ => null
        };
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);

        var first = await fixture.Poll(baseline.Memory);

        Assert.IsNotNull(first.Result);
        Assert.IsNotNull(first.Memory);
        Assert.AreEqual(202, first.Result.Single().RepositoryId);
        Assert.AreEqual(0, first.Memory.Repositories[101].Watches.Single().RecentEvents.Count);
        unavailable = false;
        fixture.Now = Baseline.AddMinutes(2);
        var retry = await fixture.Poll(first.Memory);
        Assert.IsNotNull(retry.Result);
        Assert.AreEqual(101, retry.Result.Single().RepositoryId);
        Assert.AreEqual(2, retry.Result.Single().Pushes.Count);
    }

    [TestMethod]
    public async Task WatchApplicationErrorWarnsAndLaterWatchesAndRepositoriesStillRun()
    {
        var fixture = new Fixture(Entry(101), Entry(101, branch: "release"), Entry(202));
        var failCompare = true;
        fixture.Route = (_, path) => path switch
        {
            "/projects/101/events" => Json(new[] { Push(101, 20, "main"), Push(101, 10, "main"), Push(101, 5, "release") }),
            "/projects/101/repository/compare" when failCompare && fixture.RequestUris.Last().Query.Contains("to=after-10") =>
                GitLabTestData.WithHeader(GitLabTestData.Json("{}", HttpStatusCode.ServiceUnavailable), "Retry-After", "0"),
            _ => null
        };
        var baseline = await fixture.Poll();
        Assert.IsNotNull(baseline.Memory);
        var previousWatch = baseline.Memory.Repositories[101].Watches.Single(watch => watch.Branch == "main");
        previousWatch.RecentEvents.Add(99, Baseline);
        fixture.Now = Baseline.AddMinutes(1);

        var partial = await fixture.Poll(baseline.Memory);

        Assert.IsNotNull(partial.Result);
        Assert.IsNotNull(partial.Memory);
        CollectionAssert.AreEqual(new[] { (101, "release"), (202, "main") },
            partial.Result.Select(result => (result.RepositoryId, result.Branch)).ToArray());
        var failedRepository = partial.Memory.Repositories[101];
        var failedWatch = failedRepository.Watches.Single(watch => watch.Branch == "main");
        Assert.AreEqual(fixture.Now, failedRepository.LastCheckedUtc);
        Assert.AreEqual(fixture.Now, failedWatch.LastCheckedUtc);
        Assert.AreEqual(Baseline, failedWatch.LastCompletedScanUtc);
        CollectionAssert.AreEqual(previousWatch.RecentEvents.ToArray(), failedWatch.RecentEvents.ToArray());
        Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains("'locales/en.po' on branch 'main' in repository 101")
            && warning.Contains("503")));

        failCompare = false;
        fixture.Now = Baseline.AddMinutes(2);
        var retry = await fixture.Poll(partial.Memory);
        Assert.IsNotNull(retry.Result);
        var retriedWatch = retry.Result.Single();
        Assert.AreEqual(101, retriedWatch.RepositoryId);
        Assert.AreEqual("main", retriedWatch.Branch);
        Assert.AreEqual(2, retriedWatch.Pushes.Count);
    }

    [TestMethod]
    public async Task MetadataApplicationErrorLeavesMatchedPushesRetryable()
    {
        var fixture = new Fixture(Entry(101));
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);
        fixture.Files.UploadFailure = new PluginApplicationException("Metadata storage is unavailable.");

        var partial = await fixture.Poll(baseline.Memory);

        Assert.IsFalse(partial.FlyBird);
        Assert.IsNotNull(partial.Memory);
        var failedWatch = partial.Memory.Repositories[101].Watches.Single();
        Assert.AreEqual(fixture.Now, failedWatch.LastCheckedUtc);
        Assert.AreEqual(Baseline, failedWatch.LastCompletedScanUtc);
        Assert.AreEqual(0, failedWatch.RecentEvents.Count);
        Assert.IsTrue(fixture.Warnings.Any(warning => warning.Contains("Metadata storage is unavailable")));

        fixture.Files.UploadFailure = null;
        fixture.Now = Baseline.AddMinutes(2);
        var retry = await fixture.Poll(partial.Memory);
        Assert.IsNotNull(retry.Result);
        Assert.AreEqual(101, retry.Result.Single().RepositoryId);
    }

    [TestMethod]
    public async Task ReactivationAndRetargetingSetANewBaselineAndMetadataEditsPreserveProgress()
    {
        var fixture = new Fixture(Entry(101), Entry(202), Entry(303));
        var baseline = await fixture.Poll();
        fixture.Now = Baseline.AddMinutes(1);
        fixture.Entries[0]!["metadata"] = new JsonObject { ["edited"] = true };
        fixture.Entries[1]!["enabled"] = false;
        fixture.Entries[2]!["sourceLocale"] = "en_US";

        var changed = await fixture.Poll(baseline.Memory);

        Assert.IsNotNull(changed.Result);
        Assert.IsNotNull(changed.Memory);
        Assert.AreEqual(101, changed.Result.Single().RepositoryId);
        Assert.IsFalse(changed.Memory.Repositories.ContainsKey(202));
        Assert.AreEqual(fixture.Now, changed.Memory.Repositories[303].Watches.Single().ActiveSinceUtc);
        Assert.AreEqual(Baseline, changed.Memory.Repositories[101].Watches.Single().ActiveSinceUtc);
        fixture.Now = Baseline.AddMinutes(2);
        fixture.Entries[1]!["enabled"] = true;
        var reenabled = await fixture.Poll(changed.Memory);
        Assert.IsFalse(reenabled.FlyBird);
        Assert.IsNotNull(reenabled.Memory);
        Assert.AreEqual(fixture.Now, reenabled.Memory.Repositories[202].Watches.Single().ActiveSinceUtc);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GitLabSandboxReturnsConfigurationsAndMatchingPushesAcrossRepositoriesAndBranches()
    {
        var token = Environment.GetEnvironmentVariable("GITLAB_CONFIG_SANDBOX_TOKEN");
        var repositoryId = Environment.GetEnvironmentVariable("GITLAB_CONFIG_SANDBOX_REPOSITORY");
        var baselineTime = Environment.GetEnvironmentVariable("GITLAB_CONFIG_SANDBOX_BASELINE");
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(repositoryId) ||
            string.IsNullOrWhiteSpace(baselineTime))
            Assert.Inconclusive("Set the GitLab configuration sandbox variables for this test.");

        AuthenticationCredentialsProvider[] credentials =
        [
            new(CredNames.ConnectionType, ConnectionTypes.PersonalAccessToken),
            new(CredNames.Authorization, token!)
        ];
        var warnings = new List<string>();
        var context = new InvocationContext { AuthenticationCredentialsProviders = credentials, Logger = CreateLogger(warnings) };
        var client = new BlackbirdGitlabClient(credentials);
        var files = new CapturedFiles();
        var actions = new RepositoryConfigurationActions(context, files);
        var repository = new GetRepositoryRequest { RepositoryId = repositoryId! };
        var file = new ConfigurationFileInput { FilePath = "blackbird-config.json" };
        var actionRepository = new ConfigurationRepositoryInput { RepositoryId = repository.RepositoryId };
        var actionPath = new ConfigurationPathInput { FilePath = file.FilePath };
        var picker = new ConfigurationPathDataHandler(context, actionRepository, new() { Name = "secondary" });
        var filesOnBranch = await picker.GetFolderContentAsync(new(), CancellationToken.None);
        Assert.IsTrue(filesOnBranch.Any(item => item.Id == file.FilePath));
        var get = await actions.Get(actionRepository, ActionBranch, actionPath, new()
        {
            SearchRepositoryId = repositoryId!, Branch = "secondary", FileMask = Mask
        });
        Assert.AreEqual("secondary", get.Branch);
        Assert.IsFalse(string.IsNullOrWhiteSpace(get.RepositoryNameWithNamespace));
        var byName = await actions.Get(actionRepository, ActionBranch, actionPath, new()
        {
            SearchRepositoryNameWithNamespace = get.RepositoryNameWithNamespace, Branch = "secondary", FileMask = Mask
        });
        Assert.AreEqual(get.RepositoryId, byName.RepositoryId);
        var search = await actions.Search(actionRepository, ActionBranch, actionPath, new() { ContainsTargetLocale = "fr" });
        Assert.AreEqual(2, search.Configurations.Count);
        var nested = await actions.Search(actionRepository, ActionBranch, actionPath, new() { ContainsMetadata = "Sandbox alternate" });
        Assert.AreEqual("locales/en/lc_messages/messages.po", nested.Configurations.Single().SourceFilePath);

        var now = DateTimeOffset.Parse(baselineTime!, CultureInfo.InvariantCulture);
        var poller = new ConfiguredSourcePollingList(context, files, client, () => now);
        var first = await poller.OnSourceFilesModifiedAcrossRepos(new(), repository, ConfigBranch, file);
        Assert.IsFalse(first.FlyBird);
        now = DateTimeOffset.UtcNow;
        var second = await poller.OnSourceFilesModifiedAcrossRepos(new() { Memory = first.Memory }, repository, ConfigBranch, file);
        Assert.IsTrue(second.FlyBird, string.Join(Environment.NewLine, warnings));
        Assert.IsNotNull(second.Result);
        Assert.AreEqual(4, second.Result.Count);
        var matchingFlight = second.Result.Single(result => result.RepositoryId == get.RepositoryId &&
            result.Branch == get.Branch && result.FileMask == get.FileMask);
        Assert.AreEqual(get.RepositoryNameWithNamespace, matchingFlight.RepositoryNameWithNamespace);
        Assert.AreEqual(2, second.Result.Select(result => result.RepositoryId).Distinct().Count());
        Assert.AreEqual(2, second.Result.Select(result => result.Branch).Distinct().Count());
        Assert.IsTrue(second.Result.All(result => result.Pushes.Single().Commits.Count() == 1));
        var third = await poller.OnSourceFilesModifiedAcrossRepos(new() { Memory = second.Memory }, repository, ConfigBranch, file);
        Assert.IsFalse(third.FlyBird);
    }

    private static Logger CreateLogger(List<string> warnings) => new("Debug")
    {
        LogWarning = (message, arguments) => warnings.Add(string.Format(CultureInfo.InvariantCulture,
            message ?? string.Empty, (arguments ?? []).Cast<object>().ToArray()))
    };

    private static JsonObject Entry(int repositoryId, string branch = "main", string mask = Mask, bool enabled = true)
        => new()
        {
            ["repositoryId"] = repositoryId,
            ["branch"] = branch,
            ["fileMask"] = mask,
            ["sourceLocale"] = "en",
            ["targetLocales"] = new JsonArray("fr", "pt_BR"),
            ["enabled"] = enabled,
            ["metadata"] = JsonNode.Parse("""{"workflow":[{"department":"Localization Team","priority":3}]}""")
        };

    private static object Push(int projectId, long eventId, string branch, DateTimeOffset? createdAt = null)
        => new
        {
            id = eventId, project_id = projectId, created_at = createdAt ?? PushTime, author_id = 70,
            push_data = new { commit_count = 1, action = "pushed", ref_type = "branch", @ref = branch,
                commit_from = "before", commit_to = $"after-{eventId}" }
        };

    private static object Diff(string path, bool added = false, bool deleted = false, bool renamed = false)
        => new { new_path = path, old_path = path, new_file = added, deleted_file = deleted, renamed_file = renamed };

    private static HttpResponseMessage Json<T>(T value) => GitLabTestData.Json(JsonSerializer.Serialize(value));

    private sealed class Fixture
    {
        private readonly StubHttpMessageHandler _handler;
        private readonly InvocationContext _context;

        internal Fixture(params JsonNode[] entries)
        {
            Entries = new JsonArray(entries);
            _context = GitLabTestData.CreateContext();
            _context.Logger = CreateLogger(Warnings);
            _handler = new StubHttpMessageHandler((request, _) => Task.FromResult(Respond(request)));
        }

        internal JsonArray Entries { get; }
        internal List<string> Warnings { get; } = [];
        internal CapturedFiles Files { get; } = new();
        internal DateTimeOffset Now { get; set; } = Baseline;
        internal string? FilesToMonitor { get; init; }
        internal string[]? CommitMessageMustContain { get; init; }
        internal Func<HttpMethod, string, HttpResponseMessage?>? Route { get; set; }
        internal HttpResponseMessage? ConfigurationOverride { get; init; }
        internal IReadOnlyCollection<Uri> RequestUris => _handler.RequestUris;
        internal List<string> RequestPaths => RequestUris.Select(PathFor).ToList();
        internal int CompareRequestCount => RequestPaths.Count(path => path.EndsWith("/compare"));

        internal RepositoryConfigurationActions Actions => new(_context, Files)
        {
            ClientOverride = GitLabTestData.CreateClient(_handler)
        };

        internal Task<PollingEventResponse<ConfiguredSourcePollingMemory, List<ConfiguredSourcePollingOutput>>> Poll(
            ConfiguredSourcePollingMemory? memory = null)
            => new ConfiguredSourcePollingList(_context, Files, GitLabTestData.CreateClient(_handler), () => Now)
                .OnSourceFilesModifiedAcrossRepos(new() { Memory = memory }, ConfigRepository, ConfigBranch,
                    new ConfigurationFileInput
                    {
                        FilePath = ConfigFile.FilePath,
                        FilesToMonitor = FilesToMonitor,
                        CommitMessageMustContain = CommitMessageMustContain
                    });

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = PathFor(request.RequestUri!);
            if (path == "/projects/900/repository/files/settings/blackbird.json/raw")
                return ConfigurationOverride ?? GitLabTestData.Json(Entries.ToJsonString());

            var overridden = Route?.Invoke(request.Method, path);
            if (overridden is not null)
                return overridden;

            var segments = path.Split('/');
            var projectId = int.Parse(segments[2], CultureInfo.InvariantCulture);
            return path switch
            {
                _ when segments.Length == 3 => Json(new { path_with_namespace = $"team/{projectId}" }),
                _ when path.EndsWith("/events") => Json(new[] { Push(projectId, 10, "main") }),
                _ when path.EndsWith("/compare") => Json(new { commits = new[] { new { id = "edit", message = "change" } } }),
                _ when path.EndsWith("/diff") => Json(new[] { Diff("locales/en.po") }),
                _ => throw new InvalidOperationException($"Unexpected request {request.Method} {path}")
            };
        }

        private static string PathFor(Uri uri) => Uri.UnescapeDataString(uri.AbsolutePath["/api/v4".Length..]);
    }

    private sealed class CapturedFiles : IFileManagementClient
    {
        internal Dictionary<string, (string ContentType, string Text)> Uploads { get; } = new();
        internal Exception? UploadFailure { get; set; }

        public async Task<FileReference> UploadAsync(Stream stream, string contentType, string fileName)
        {
            if (UploadFailure is { } failure)
                throw failure;

            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            Uploads[fileName] = (contentType, await reader.ReadToEndAsync());
            return new FileReference { Name = fileName, ContentType = contentType };
        }

        public Task<Stream> DownloadAsync(FileReference reference) => throw new NotSupportedException();
    }
}
