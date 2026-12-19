using AppServices;
using AppServices.Scheduling;
using AppServices.Sonos;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TestDb;

namespace Services;

public sealed class SonosServiceTests
{
    [Theory]
    [InlineData("UTC", "2026-11-23T08:00:15Z")]
    [InlineData("America/New_York", "2026-11-23T13:00:15Z")]
    [InlineData("Eastern Standard Time", "2026-11-23T13:00:15Z")]
    public async Task WorkerClaimsOccurrenceOnceBeforePlayback(string timeZoneId, string currentUtc)
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        var now = DateTimeOffset.Parse(currentUtc, CultureInfo.InvariantCulture);
        var time = new FakeTimeProvider(now);
        fixture.Db.Schedules.Add(new Schedule {
            GroupId = 1,
            Name = "Morning",
            LocalTime = "08:00",
            TimeZoneId = timeZoneId,
            LibraryObjectId = "S:root",
            OnlyIfIdle = true,
            Speakers = [new() { SpeakerId = 1, Volume = 10 }]
        });
        await fixture.Db.SaveChangesAsync();
        var services = new ServiceCollection();
        services.AddSingleton<AppDbContext>(fixture.Db);
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(fixture.Service);
        services.AddSingleton(new AuditService(fixture.Db, time, new HttpContextAccessor()));
        services.AddSingleton<ILogger<ExceptionLogService>>(NullLogger<ExceptionLogService>.Instance);
        services.AddSingleton<ExceptionLogService>();
        using var provider = services.BuildServiceProvider();
        var worker = new ScheduleWorker(provider.GetRequiredService<IServiceScopeFactory>(), time, provider.GetRequiredService<ExceptionLogService>());
        await worker.TickAsync(CancellationToken.None);
        var count = fixture.Http.Enqueued.Count;
        count.ShouldBe(3);
        fixture.Http.Calls.ShouldContain("192.168.1.20:RemoveAllTracksFromQueue");
        (await fixture.Db.ScheduleRuns.SingleAsync()).Status.ShouldBe(ScheduleRunStatus.Completed);
        await worker.TickAsync(CancellationToken.None);
        fixture.Http.Enqueued.Count.ShouldBe(count);
        (await fixture.Db.ScheduleRuns.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task DiscoveryUsesCachedTopologyAndUpdatesOfflineRooms()
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        fixture.Http.OfflineOffice = true;
        await fixture.Service.RefreshAsync(1, CancellationToken.None);
        var kitchen = await fixture.Db.Speakers.SingleAsync(x => x.Id == 1);
        kitchen.IsOnline.ShouldBeTrue();
        kitchen.Volume.ShouldBe(22);
        (await fixture.Db.Speakers.SingleAsync(x => x.Id == 2)).IsOnline.ShouldBeFalse();
        fixture.Http.Calls.ShouldNotContain(x => x.Contains("192.168.1.1:", StringComparison.Ordinal));
        (await fixture.Db.Groups.SingleAsync()).LastRefreshedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task DiscoveryFallsBackToSubnetWhenNoCachedSpeakerExists()
    {
        using var fixture = new Fixture();
        fixture.Db.Groups.Add(new NetworkGroup { Id = 1, Name = "Single host", Subnet = "192.168.1.20/32" });
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.RefreshAsync(1, CancellationToken.None);
        var speakers = await fixture.Db.Speakers.ToListAsync();
        speakers.ShouldHaveSingleItem();
        speakers[0].Address.ShouldBe("192.168.1.20");
        speakers[0].IsOnline.ShouldBeTrue();
    }

    [Fact]
    public async Task DaySelectionReplacesTheQueueAndSeeksToTheSelectedTrack()
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        fixture.Http.ExistingQueueCount = 5;
        var result = await fixture.Service.PlaySelectionAsync([(1, 12)], 1, "S:root", "DayOfYearTrack", true,
            DateTimeOffset.Parse("2026-08-01T08:00:00-04:00", CultureInfo.InvariantCulture), CancellationToken.None);
        result.ShouldBe("Started playback at track 2 of 3 in Kitchen.");
        fixture.Http.Enqueued.ShouldBe(["x-file-cifs://nas/first.mp3", "x-file-cifs://nas/second.mp3", "x-file-cifs://nas/third.mp3"]);
        fixture.Http.EnqueuedMetadata[1].ShouldContain("Second");
        fixture.Http.SeekTargets.ShouldBe(["2"]);
        var clear = fixture.Http.Calls.IndexOf("192.168.1.20:RemoveAllTracksFromQueue");
        clear.ShouldBeGreaterThan(0);
        fixture.Http.Calls[clear - 1].ShouldBe("192.168.1.20:GetTransportInfo");
        fixture.Http.Calls.Skip(clear).Take(8).ShouldBe([
            "192.168.1.20:RemoveAllTracksFromQueue",
            "192.168.1.20:AddURIToQueue", "192.168.1.20:AddURIToQueue", "192.168.1.20:AddURIToQueue",
            "192.168.1.20:SetAVTransportURI", "192.168.1.20:Seek", "192.168.1.20:SetPlayMode", "192.168.1.20:Play"
        ]);
        fixture.Http.Calls.ShouldContain(x => x.EndsWith("SetVolume", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImmediateRandomSelectionQueuesAllTracksAndStartsWithinTheSelection()
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        fixture.Http.ExistingQueueCount = 5;

        await fixture.Service.PlayAsync(1, "S:root", "RandomTrack", CancellationToken.None);

        fixture.Http.Enqueued.ShouldBe(["x-file-cifs://nas/first.mp3", "x-file-cifs://nas/second.mp3", "x-file-cifs://nas/third.mp3"]);
        fixture.Http.SeekTargets.ShouldHaveSingleItem().ShouldBeOneOf("6", "7", "8");
        fixture.Http.Calls.ShouldNotContain("192.168.1.20:RemoveAllTracksFromQueue");
    }

    [Fact]
    public async Task IdlePolicyChecksLiveCoordinatorAndProtectsAllPlayingMembers()
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        fixture.Http.CombinedPlayingGroup = true;
        var result = await fixture.Service.PlaySelectionAsync([(1, 12), (2, 15)], 1, "S:root", "PlayAll", true,
            DateTimeOffset.UtcNow, CancellationToken.None);
        result.ShouldStartWith("Skipped");
        fixture.Http.Enqueued.ShouldBeEmpty();
        fixture.Http.Calls.ShouldNotContain(x => x.EndsWith("BecomeCoordinatorOfStandaloneGroup", StringComparison.Ordinal));
        fixture.Http.Calls.ShouldNotContain(x => x.EndsWith("SetVolume", StringComparison.Ordinal));
        fixture.Http.Calls.ShouldNotContain(x => x.EndsWith("RemoveAllTracksFromQueue", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IdleSchedulePreservesQueueWhenPlaybackStartsDuringPreparation()
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        fixture.Http.ExistingQueueCount = 5;
        fixture.Http.TransportStates.Enqueue("STOPPED");
        fixture.Http.TransportStates.Enqueue("STOPPED");
        fixture.Http.TransportStates.Enqueue("PLAYING");

        await Should.ThrowAsync<ClientError>(() => fixture.Service.PlaySelectionAsync([(1, 12)], 1, "S:root", "PlayAll", true,
            DateTimeOffset.UtcNow, CancellationToken.None));

        fixture.Http.Calls.ShouldNotContain("192.168.1.20:RemoveAllTracksFromQueue");
        fixture.Http.ExistingQueueCount.ShouldBe(5);
        fixture.Http.Enqueued.ShouldBeEmpty();
    }

    [Fact]
    public async Task FolderPlaybackQueuesWholeSubtreeAndDelegatesUnselectedRooms()
    {
        using var fixture = new Fixture();
        await fixture.Db.SeedAsync<NetworkGroup>();
        fixture.Http.CombinedPlayingGroup = true;
        await fixture.Service.PlaySelectionAsync([(1, null)], 1, "S:root", "PlayAll", false, DateTimeOffset.UtcNow, CancellationToken.None);
        fixture.Http.Enqueued.ShouldBe(["x-file-cifs://nas/first.mp3", "x-file-cifs://nas/second.mp3", "x-file-cifs://nas/third.mp3"]);
        fixture.Http.SeekTargets.ShouldBe(["1"]);
        var delegateAt = fixture.Http.Calls.FindIndex(x => x.EndsWith("DelegateGroupCoordinationTo", StringComparison.Ordinal));
        var detachAt = fixture.Http.Calls.FindIndex(x => x.EndsWith("BecomeCoordinatorOfStandaloneGroup", StringComparison.Ordinal));
        delegateAt.ShouldBeGreaterThanOrEqualTo(0);
        detachAt.ShouldBeGreaterThan(delegateAt);
    }

    [Fact]
    public async Task RejectsOffSpeakerControlUrls()
    {
        using var fixture = new Fixture();
        fixture.Http.BadControlUrl = true;
        await Should.ThrowAsync<SonosException>(() => fixture.Client.GetSpeakerAsync(new Uri("http://192.168.1.20:1400/xml/device_description.xml"), CancellationToken.None));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly HttpClient _httpClient;
        public TestDbContext Db { get; }
        public FakeSonosMessageHandler Http { get; } = new();
        public SonosClient Client { get; }
        public SonosService Service { get; }
        public Fixture()
        {
            _connection.Open();
            Db = new(_connection);
            Db.Database.EnsureCreated();
            _httpClient = new(Http);
            Client = new(_httpClient);
            var time = new FakeTimeProvider();
            Service = new(Db, Client, time, new AuditService(Db, time, new HttpContextAccessor()));
        }
        public void Dispose()
        {
            Db.Dispose();
            _httpClient.Dispose();
            _connection.Dispose();
        }
    }
}
