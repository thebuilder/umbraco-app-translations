using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using NPoco;
using TheBuilder.AppTranslations.Core.Messages;
using TheBuilder.AppTranslations.Core.Sources;
using TheBuilder.AppTranslations.Core.Synchronization;
using TheBuilder.AppTranslations.Core.Validation;
using TheBuilder.AppTranslations.ManagementApi;
using TheBuilder.AppTranslations.Persistence;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Infrastructure.Persistence;
using Umbraco.Cms.Infrastructure.Scoping;

namespace TheBuilder.AppTranslations.Tests;

/// <summary>The management API on top of the real store, with SQLite behind it.</summary>
public sealed class ManagementApiPersistenceTests : IDisposable
{
    private static readonly Guid SourceId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Database _database;
    private readonly UmbracoTranslationStore _store;

    public ManagementApiPersistenceTests()
    {
        _connection.Open();
        _database = new Database(_connection, DatabaseType.SQLite);
        CreateSchema();
        _store = new UmbracoTranslationStore(Scopes.Over(_database), Proxy<IEventAggregator>.Answering(_ => Task.CompletedTask), TimeProvider.System);
    }

    public void Dispose()
    {
        _database.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task A_rejected_translation_leaves_nothing_behind_for_the_site_to_serve()
    {
        ShipEnglishGreeting();

        var response = await Messages().SaveOverride(new(SourceId, "website", "greeting", "da", "Hej", null), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(response.Result);
        Assert.Equal(0, _database.ExecuteScalar<int>($"SELECT COUNT(*) FROM {Constants.Tables.Messages} WHERE Locale = 'da'"));
    }

    [Fact]
    public async Task An_accepted_translation_in_a_new_locale_is_served()
    {
        ShipEnglishGreeting();

        await Messages().SaveOverride(new(SourceId, "website", "greeting", "da", "Hej {name}", null), CancellationToken.None);

        var served = Assert.Single(await _store.GetOutputMessagesAsync("da", "website", CancellationToken.None));
        Assert.Equal("Hej {name}", served.Override?.Value);
    }

    [Fact]
    public async Task An_unknown_key_cannot_be_translated()
    {
        var response = await Messages().SaveOverride(new(SourceId, "website", "missing", "da", "Hej", null), CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(response.Result);
    }

    [Fact]
    public async Task An_empty_row_left_by_an_earlier_version_is_not_served()
    {
        ShipEnglishGreeting();
        await _store.EnsureMessageAsync(new(SourceId, "website", "greeting", "da"), CancellationToken.None);

        Assert.Empty(await _store.GetOutputMessagesAsync("da", "website", CancellationToken.None));
    }

    [Fact]
    public async Task A_new_source_cannot_take_an_alias_in_use()
    {
        await Sources().CreateSource(Request("website", "Website"), CancellationToken.None);

        var response = await Sources().CreateSource(Request("website", "Shop"), CancellationToken.None);

        var refused = Assert.IsType<BadRequestObjectResult>(response.Result);
        Assert.Equal("The alias 'website' is already used by the source 'Website'.", refused.Value);
    }

    [Fact]
    public async Task A_source_cannot_be_renamed_to_an_alias_in_use_but_keeps_its_own()
    {
        await Sources().CreateSource(Request("website", "Website"), CancellationToken.None);
        await Sources().CreateSource(Request("shop", "Shop"), CancellationToken.None);
        var shop = (await _store.GetSourceByAliasAsync("shop", CancellationToken.None))!.Id;

        var renamed = await Sources().UpdateSource(shop, Request("website", "Shop"), CancellationToken.None);
        await Sources().UpdateSource(shop, Request("shop", "Web shop"), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(renamed.Result);
        Assert.Equal("Web shop", (await _store.GetSourceAsync(shop, CancellationToken.None))?.DisplayName);
    }

    [Fact]
    public async Task Sync_history_keeps_the_newest_two_hundred_of_each_source()
    {
        await Sources().CreateSource(Request("website", "Website"), CancellationToken.None);
        await Sources().CreateSource(Request("shop", "Shop"), CancellationToken.None);
        var website = (await _store.GetSourceByAliasAsync("website", CancellationToken.None))!.Id;
        var shop = (await _store.GetSourceByAliasAsync("shop", CancellationToken.None))!.Id;
        await _store.RecordFailedSynchronizationAsync(Failure(shop, 0), CancellationToken.None);

        for (var hour = 0; hour < 203; hour++)
            await _store.RecordFailedSynchronizationAsync(Failure(website, hour), CancellationToken.None);

        var history = await _store.GetSyncHistoryAsync(website, CancellationToken.None);
        Assert.Equal(200, history.Count);
        Assert.Equal("run 202", history[0].Revision);
        Assert.Equal("run 3", history[^1].Revision);
        Assert.Single(await _store.GetSyncHistoryAsync(shop, CancellationToken.None));
    }

    [Fact]
    public async Task A_successful_sync_trims_the_history_too()
    {
        await Sources().CreateSource(Request("website", "Website"), CancellationToken.None);
        var source = (await _store.GetSourceByAliasAsync("website", CancellationToken.None))!;
        for (var hour = 0; hour < 200; hour++)
            await _store.RecordFailedSynchronizationAsync(Failure(source.Id, hour), CancellationToken.None);

        var lease = (await _store.TryAcquireSynchronizationLeaseAsync(source, TimeSpan.FromMinutes(5), CancellationToken.None))!;
        await _store.ApplySynchronizationAsync(source, lease, [], "latest", DateTimeOffset.UtcNow, CancellationToken.None);

        var history = await _store.GetSyncHistoryAsync(source.Id, CancellationToken.None);
        Assert.Equal(200, history.Count);
        Assert.Equal("latest", history[0].Revision);
        Assert.Equal("run 1", history[^1].Revision);
    }

    private static TranslationSyncResult Failure(Guid sourceId, int hour)
    {
        var startedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddHours(hour);
        return new(Guid.NewGuid(), sourceId, $"run {hour}", startedAt, startedAt, TranslationSyncStatus.Failed, 0, 0, 0, 0, "Down");
    }

    private static SourceRequest Request(string alias, string name) => new(
        alias, name, Enabled: true, "https://translations.example/{locale}.json", SecretName: null, TimeoutSeconds: 10,
        MaximumResponseBytes: 10_000_000, ["en"], "website", NamespaceMode.Fixed, MessageFormat.Icu);

    private MessagesController Messages() => new(_store, _store, new MessageFormatValidator(), null!, null!)
    {
        ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } },
    };

    private SourcesController Sources() => new(_store, null!, TimeProvider.System);

    private void ShipEnglishGreeting() => _database.Insert(new MessageRow
    {
        Id = Guid.NewGuid(), SourceId = SourceId, Namespace = "website", Key = "greeting", Locale = "en",
        DefaultValue = "Hello {name}", Format = "Icu", ArgumentSignature = """{"name":"string"}""",
        SourceRevision = "1", DefaultChecksum = "1", FirstSeenAt = DateTime.UnixEpoch, LastSeenAt = DateTime.UnixEpoch,
        State = "Active",
    });

    private void CreateSchema()
    {
        _database.Execute($"""
            CREATE TABLE {Constants.Tables.Sources} (
                Id TEXT PRIMARY KEY, Alias TEXT UNIQUE, DisplayName TEXT, TransportKind TEXT, TransportConfiguration TEXT,
                ParserKind TEXT, ParserConfiguration TEXT, Enabled INTEGER, LastSuccessfulRevision TEXT, LastSuccessfulSync TEXT,
                CreatedAt TEXT, UpdatedAt TEXT, SyncLeaseId TEXT, SyncLeaseExpiresAt TEXT, SyncIntervalMinutes INTEGER)
            """);
        _database.Execute($"""
            CREATE TABLE {Constants.Tables.Messages} (
                Id TEXT PRIMARY KEY, SourceId TEXT, Namespace TEXT, [Key] TEXT, Locale TEXT, DefaultValue TEXT, Format TEXT,
                ArgumentSignature TEXT, Description TEXT, SourceRevision TEXT, DefaultChecksum TEXT,
                PreviousDefaultChecksum TEXT, FirstSeenAt TEXT, LastSeenAt TEXT, State TEXT)
            """);
        _database.Execute($"""
            CREATE TABLE {Constants.Tables.Overrides} (
                MessageId TEXT PRIMARY KEY, Value TEXT, SourceChecksumAtEdit TEXT, Version INTEGER,
                CreatedAt TEXT, CreatedBy TEXT, UpdatedAt TEXT, UpdatedBy TEXT)
            """);
        _database.Execute($"""
            CREATE TABLE {Constants.Tables.Syncs} (
                Id TEXT PRIMARY KEY, SourceId TEXT, Revision TEXT, StartedAt TEXT, CompletedAt TEXT, Status TEXT,
                AddedCount INTEGER, ChangedCount INTEGER, MissingCount INTEGER, InvalidCount INTEGER, Error TEXT)
            """);
        _database.Execute($"INSERT INTO {Constants.Tables.Sources} (Id, Alias) VALUES (@0, 'seeded')", SourceId);
    }

    /// <summary>Umbraco scopes that hand out the test's own database.</summary>
    private static class Scopes
    {
        public static IScopeProvider Over(IDatabase database)
        {
            var umbracoDatabase = Proxy<IUmbracoDatabase>.Answering((method, arguments) => method.Invoke(database, arguments));
            var scope = Proxy<IScope>.Answering(method => method.Name switch
            {
                "get_Database" => umbracoDatabase,
                nameof(IScope.Complete) => true,
                _ => null,
            });
            return Proxy<IScopeProvider>.Answering(_ => scope);
        }
    }

    public class Proxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _answer = null!;

        public static T Answering(Func<MethodInfo, object?> answer) => Answering((method, _) => answer(method));

        public static T Answering(Func<MethodInfo, object?[]?, object?> answer)
        {
            var proxy = Create<T, Proxy<T>>();
            ((Proxy<T>)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer(targetMethod!, args);
    }
}
