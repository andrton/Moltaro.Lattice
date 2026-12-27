using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Tests.Database;

public sealed class LatticeDatabaseOptionsTests
{
    private static readonly LatticeSchema Schema = TestData.Schema;
    private static readonly ILatticePersistenceProvider Provider = new UnusedPersistenceProvider();
    private const long FourMebibytes = 4 * 1024 * 1024;
    private static readonly Uri Master = new("lattice://127.0.0.1:7400");

    [Fact]
    public void Defaults_select_a_durable_master()
    {
        var options = new LatticeDatabaseOptions();

        Assert.Equal(LatticeRoleEnum.Master, options.Role);
        Assert.Equal(LatticePersistenceModeEnum.Durable, options.PersistenceMode);
    }

    [Fact]
    public void A_provider_attempt_defaults_to_five_seconds_and_accepts_one_tick_through_one_day()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), new LatticeDatabaseOptions().PersistenceAttemptTimeout);
        var day = TimeSpan.FromDays(1);
        var tick = TimeSpan.FromTicks(1);

        AssertInvalid(Options(-tick));
        AssertInvalid(Options(Timeout.InfiniteTimeSpan));
        AssertInvalid(Options(TimeSpan.Zero));
        Options(tick).Validate();
        Options(tick + tick).Validate();
        Options(day - tick).Validate();
        Options(day).Validate();
        AssertInvalid(Options(day + tick));

        static LatticeDatabaseOptions Options(TimeSpan timeout) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = Provider,
            PersistenceAttemptTimeout = timeout,
        };
    }

    [Fact]
    public void The_store_is_awaited_thirty_seconds_and_the_leadership_checked_every_five_and_both_accept_one_tick_through_one_day()
    {
        var defaults = new LatticeDatabaseOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.PersistenceRecoveryTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), defaults.LeadershipCheckInterval);
        var day = TimeSpan.FromDays(1);
        var tick = TimeSpan.FromTicks(1);

        foreach (var options in new Func<TimeSpan, LatticeDatabaseOptions>[] { Recovery, Interval })
        {
            AssertInvalid(options(-tick));
            AssertInvalid(options(Timeout.InfiniteTimeSpan));
            AssertInvalid(options(TimeSpan.Zero));
            options(tick).Validate();
            options(tick + tick).Validate();
            options(day - tick).Validate();
            options(day).Validate();
            AssertInvalid(options(day + tick));
        }

        static LatticeDatabaseOptions Recovery(TimeSpan timeout) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = Provider,
            PersistenceRecoveryTimeout = timeout,
        };

        static LatticeDatabaseOptions Interval(TimeSpan interval) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = Provider,
            LeadershipCheckInterval = interval,
        };
    }

    [Fact]
    public void Checkpoints_start_at_64_MiB_of_journal_or_five_seconds_and_refuse_triggers_out_of_range()
    {
        var defaults = new LatticeDatabaseOptions();
        Assert.Equal(64L * 1024 * 1024, defaults.CheckpointJournalBytes);
        Assert.Equal(TimeSpan.FromSeconds(5), defaults.CheckpointAge);
        var day = TimeSpan.FromDays(1);
        var tick = TimeSpan.FromTicks(1);

        AssertInvalid(Bytes(0));
        AssertInvalid(Bytes(-1));
        Bytes(1).Validate();
        Bytes(long.MaxValue).Validate();

        AssertInvalid(Age(TimeSpan.Zero));
        AssertInvalid(Age(-tick));
        AssertInvalid(Age(Timeout.InfiniteTimeSpan));
        Age(tick).Validate();
        Age(day).Validate();
        AssertInvalid(Age(day + tick));

        static LatticeDatabaseOptions Bytes(long bytes) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = Provider,
            CheckpointJournalBytes = bytes,
        };

        static LatticeDatabaseOptions Age(TimeSpan age) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = Provider,
            CheckpointAge = age,
        };
    }

    [Fact]
    public void Durable_master_with_provider_is_valid()
    {
        new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = Provider }.Validate();
        new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = Provider, Schema = Schema }.Validate();
    }

    [Fact]
    public void Durable_master_requires_provider()
    {
        AssertInvalid(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Schema = Schema });
    }

    [Fact]
    public void Memory_only_master_with_schema_is_valid()
    {
        new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
        }.Validate();
    }

    [Fact]
    public void Memory_only_master_requires_schema()
    {
        AssertInvalid(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly });
    }

    [Fact]
    public void Memory_only_master_rejects_provider()
    {
        AssertInvalid(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            PersistenceProvider = Provider,
        });
    }

    [Fact]
    public void Master_rejects_master_uri()
    {
        AssertInvalid(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = Provider, MasterUri = Master });
    }

    [Fact]
    public void Memory_only_child_with_master_uri_is_valid()
    {
        Child(Master).Validate();
    }

    [Fact]
    public void Child_is_never_silently_downgraded_from_durable()
    {
        AssertInvalid(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Role = LatticeRoleEnum.Child, MasterUri = Master });
    }

    [Fact]
    public void Child_requires_an_absolute_master_uri()
    {
        AssertInvalid(Child(masterUri: null));
        AssertInvalid(Child(new Uri("master", UriKind.Relative)));
    }

    [Fact]
    public void Child_rejects_provider_and_schema()
    {
        AssertInvalid(Child(Master, provider: Provider));
        AssertInvalid(Child(Master, schema: Schema));
    }

    [Fact]
    public void Read_limits_are_unset_by_default_and_any_positive_one_is_valid()
    {
        var options = new LatticeDatabaseOptions();

        Assert.Null(options.ReadMemoryLimit);
        Assert.Null(options.ReadTimeLimit);
        MemoryOnlyMaster(readMemoryLimit: 1, readTimeLimit: TimeSpan.FromTicks(1)).Validate();
        MemoryOnlyMaster(readMemoryLimit: long.MaxValue, readTimeLimit: TimeSpan.MaxValue).Validate();
    }

    [Fact]
    public void Read_limit_that_is_set_and_not_positive_is_refused()
    {
        AssertInvalid(MemoryOnlyMaster(readMemoryLimit: 0, readTimeLimit: null));
        AssertInvalid(MemoryOnlyMaster(readMemoryLimit: -1, readTimeLimit: null));
        AssertInvalid(MemoryOnlyMaster(readMemoryLimit: null, readTimeLimit: TimeSpan.Zero));
        AssertInvalid(MemoryOnlyMaster(readMemoryLimit: null, readTimeLimit: TimeSpan.FromTicks(-1)));
    }

    // The memory budget of an instance (LatticeDatabaseOptions.MemoryLimit): unset by default, and refused by
    // Validate when it is set below one segment of the memory of the engine, 4 MiB.
    [Fact]
    public void Memory_limit_is_unset_by_default_and_any_value_of_at_least_4_MiB_is_valid()
    {
        Assert.Null(new LatticeDatabaseOptions().MemoryLimit);

        MemoryOnlyMaster(memoryLimit: null).Validate();
        MemoryOnlyMaster(memoryLimit: FourMebibytes).Validate();
        MemoryOnlyMaster(memoryLimit: FourMebibytes + 1).Validate();
        MemoryOnlyMaster(memoryLimit: long.MaxValue).Validate();
    }

    [Fact]
    public void Memory_limit_that_is_set_and_smaller_than_4_MiB_is_refused()
    {
        AssertInvalid(MemoryOnlyMaster(memoryLimit: FourMebibytes - 1));
        AssertInvalid(MemoryOnlyMaster(memoryLimit: 0));
        AssertInvalid(MemoryOnlyMaster(memoryLimit: -1));
        AssertInvalid(MemoryOnlyMaster(memoryLimit: long.MinValue));
    }

    [Fact]
    public void Lock_requests_wait_for_thirty_seconds_by_default()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), new LatticeDatabaseOptions().LockAcquisitionTimeout);
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master)]
    [InlineData(LatticeRoleEnum.Child)]
    public void The_default_lock_wait_must_be_between_one_tick_and_one_day(LatticeRoleEnum role)
    {
        var tick = TimeSpan.FromTicks(1);
        var day = TimeSpan.FromDays(1);

        Options(tick).Validate();
        Options(tick + tick).Validate();
        Options(day - tick).Validate();
        Options(day).Validate();
        AssertInvalid(Options(day + tick));
        AssertInvalid(Options(TimeSpan.Zero));
        AssertInvalid(Options(-tick));
        AssertInvalid(Options(Timeout.InfiniteTimeSpan));

        LatticeDatabaseOptions Options(TimeSpan timeout) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = role,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = role == LatticeRoleEnum.Master ? Schema : null,
            MasterUri = role == LatticeRoleEnum.Child ? Master : null,
            LockAcquisitionTimeout = timeout,
        };
    }

    [Fact]
    public void Delivery_defaults_use_the_instance_budget_and_allow_thirty_seconds()
    {
        var options = new LatticeDatabaseOptions();
        Assert.Null(options.PendingDeliveryByteLimit);
        Assert.Equal(TimeSpan.FromSeconds(30), options.SlowPeerTimeout);
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public void Both_roles_validate_delivery_limits_even_when_they_do_not_listen(LatticeRoleEnum role, bool listening)
    {
        var tick = TimeSpan.FromTicks(1);
        var day = TimeSpan.FromDays(1);

        Options(null, tick).Validate();
        Options(1, tick + tick).Validate();
        Options(2, day - tick).Validate();
        Options(long.MaxValue, day).Validate();

        AssertInvalid(Options(0, day));
        AssertInvalid(Options(-1, day));
        AssertInvalid(Options(long.MinValue, day));
        AssertInvalid(Options(1, -tick));
        AssertInvalid(Options(1, TimeSpan.Zero));
        AssertInvalid(Options(1, Timeout.InfiniteTimeSpan));
        AssertInvalid(Options(1, day + tick));

        LatticeDatabaseOptions Options(long? limit, TimeSpan timeout) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = role,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = role == LatticeRoleEnum.Master ? Schema : null,
            ListenUri = listening ? Master : null,
            MasterUri = role == LatticeRoleEnum.Child ? Master : null,
            PendingDeliveryByteLimit = limit,
            SlowPeerTimeout = timeout,
        };
    }

    // The number of children a listening master loads at once (LatticeDatabaseOptions.ConcurrentChildLoadLimit):
    // 10 by default, any positive value up to Int32.MaxValue, on either role, whether or not it listens.
    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public void Concurrent_child_load_limit_is_ten_by_default_and_any_positive_value_is_valid_on_both_roles(LatticeRoleEnum role, bool listening)
    {
        Assert.Equal(10, new LatticeDatabaseOptions().ConcurrentChildLoadLimit);

        LoadLimitOptions(role, listening, 1).Validate();
        LoadLimitOptions(role, listening, 10).Validate();
        LoadLimitOptions(role, listening, int.MaxValue).Validate();
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public async Task Concurrent_child_load_limit_of_zero_or_less_is_refused_at_validation_and_at_open_on_both_roles(LatticeRoleEnum role, bool listening)
    {
        foreach (var limit in new[] { 0, -1, int.MinValue })
        {
            var options = LoadLimitOptions(role, listening, limit);

            ExpectInvalid(Assert.Throws<LatticeException>(options.Validate));
            ExpectInvalid(await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask().WaitAsync(TestWait.Bound)));
        }

        static void ExpectInvalid(LatticeException failure)
        {
            Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
            Assert.Contains(nameof(LatticeDatabaseOptions.ConcurrentChildLoadLimit), failure.Message);
        }
    }

    private static LatticeDatabaseOptions LoadLimitOptions(LatticeRoleEnum role, bool listening, int limit) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = role,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = role == LatticeRoleEnum.Master ? Schema : null,
        ListenUri = listening ? Master : null,
        MasterUri = role == LatticeRoleEnum.Child ? Master : null,
        ConcurrentChildLoadLimit = limit,
    };

    [Fact]
    public void A_child_pauses_100_milliseconds_first_and_5_seconds_at_most_between_two_attempts_by_default()
    {
        var options = new LatticeDatabaseOptions();

        Assert.Equal(TimeSpan.FromMilliseconds(100), options.ShortestReconnectPause);
        Assert.Equal(TimeSpan.FromSeconds(5), options.LongestReconnectPause);
    }

    // Only a child pauses, and either role refuses what no child could use.
    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public void Reconnect_pauses_from_one_millisecond_through_one_day_are_valid_on_both_roles_when_the_shortest_is_not_above_the_longest(LatticeRoleEnum role, bool listening)
    {
        var tick = TimeSpan.FromTicks(1);
        var least = TimeSpan.FromMilliseconds(1);
        var day = TimeSpan.FromDays(1);

        PauseOptions(role, listening, least, least).Validate();
        PauseOptions(role, listening, least, day).Validate();
        PauseOptions(role, listening, least + tick, least + tick).Validate();
        PauseOptions(role, listening, day - tick, day).Validate();
        PauseOptions(role, listening, day, day).Validate();
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public async Task Reconnect_pauses_out_of_their_range_or_with_the_shortest_above_the_longest_are_refused_at_validation_and_at_open_on_both_roles(LatticeRoleEnum role, bool listening)
    {
        var tick = TimeSpan.FromTicks(1);
        var least = TimeSpan.FromMilliseconds(1);
        var day = TimeSpan.FromDays(1);

        foreach (var pause in new[] { least - tick, TimeSpan.Zero, -tick, Timeout.InfiniteTimeSpan, TimeSpan.MinValue })
        {
            await ExpectInvalidAsync(pause, day, nameof(LatticeDatabaseOptions.ShortestReconnectPause));
        }

        foreach (var pause in new[] { day + tick, TimeSpan.MaxValue, least - tick, TimeSpan.Zero, Timeout.InfiniteTimeSpan })
        {
            await ExpectInvalidAsync(least, pause, nameof(LatticeDatabaseOptions.LongestReconnectPause));
        }

        await ExpectInvalidAsync(day + tick, day + tick, nameof(LatticeDatabaseOptions.ShortestReconnectPause));
        await ExpectInvalidAsync(least + tick, least, nameof(LatticeDatabaseOptions.ShortestReconnectPause));

        async Task ExpectInvalidAsync(TimeSpan shortest, TimeSpan longest, string named)
        {
            var options = PauseOptions(role, listening, shortest, longest);
            var refusals = new[]
            {
                Assert.Throws<LatticeException>(options.Validate),
                await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask().WaitAsync(TestWait.Bound)),
            };

            Assert.All(refusals, refusal =>
            {
                Assert.Equal(LatticeErrorEnum.InvalidConfiguration, refusal.Error);
                Assert.Contains(named, refusal.Message);
            });
        }
    }

    private static LatticeDatabaseOptions PauseOptions(LatticeRoleEnum role, bool listening, TimeSpan shortest, TimeSpan longest) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = role,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = role == LatticeRoleEnum.Master ? Schema : null,
        ListenUri = listening ? Master : null,
        MasterUri = role == LatticeRoleEnum.Child ? Master : null,
        ShortestReconnectPause = shortest,
        LongestReconnectPause = longest,
    };

    // Only a child reloads, and either role refuses what no child could use. Zero is a value of its own: a read does not
    // wait for the reload at all.
    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public void A_reload_makes_reads_wait_for_two_seconds_by_default_and_zero_through_one_day_are_valid_on_both_roles(LatticeRoleEnum role, bool listening)
    {
        Assert.Equal(TimeSpan.FromSeconds(2), new LatticeDatabaseOptions().ReloadReadTimeout);
        var tick = TimeSpan.FromTicks(1);
        var day = TimeSpan.FromDays(1);

        foreach (var timeout in new[] { TimeSpan.Zero, tick, tick + tick, day - tick, day })
        {
            ReloadOptions(role, listening, timeout).Validate();
        }
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master, true)]
    [InlineData(LatticeRoleEnum.Master, false)]
    [InlineData(LatticeRoleEnum.Child, false)]
    public async Task A_wait_of_a_read_for_a_reload_below_zero_or_above_one_day_is_refused_at_validation_and_at_open_on_both_roles(LatticeRoleEnum role, bool listening)
    {
        var tick = TimeSpan.FromTicks(1);
        foreach (var timeout in new[] { -tick, Timeout.InfiniteTimeSpan, TimeSpan.MinValue, TimeSpan.FromDays(1) + tick, TimeSpan.MaxValue })
        {
            var options = ReloadOptions(role, listening, timeout);
            var refusals = new[]
            {
                Assert.Throws<LatticeException>(options.Validate),
                await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask().WaitAsync(TestWait.Bound)),
            };

            Assert.All(refusals, refusal =>
            {
                Assert.Equal(LatticeErrorEnum.InvalidConfiguration, refusal.Error);
                Assert.Contains(nameof(LatticeDatabaseOptions.ReloadReadTimeout), refusal.Message);
            });
        }
    }

    private static LatticeDatabaseOptions ReloadOptions(LatticeRoleEnum role, bool listening, TimeSpan timeout) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = role,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = role == LatticeRoleEnum.Master ? Schema : null,
        ListenUri = listening ? Master : null,
        MasterUri = role == LatticeRoleEnum.Child ? Master : null,
        ReloadReadTimeout = timeout,
    };

    // The open timeout (LatticeDatabaseOptions.OpenTimeout): 30 seconds by default, finite and positive, and
    // checked by Validate for every role: a child waits for its master by it, and a master bounds by it its
    // own open, the lookup of its host name and the wait of a connected child for its turn to load.
    [Fact]
    public void Open_timeout_is_30_seconds_by_default_and_any_finite_positive_value_is_valid()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), new LatticeDatabaseOptions().OpenTimeout);

        Child(Master, openTimeout: TimeSpan.FromTicks(1)).Validate();
        Child(Master, openTimeout: TimeSpan.FromDays(1)).Validate();
    }

    [Fact]
    public void Open_timeout_that_is_zero_negative_infinite_or_longer_than_a_day_is_refused()
    {
        AssertInvalid(Child(Master, openTimeout: TimeSpan.Zero));
        AssertInvalid(Child(Master, openTimeout: TimeSpan.FromTicks(-1)));
        AssertInvalid(Child(Master, openTimeout: Timeout.InfiniteTimeSpan));
        AssertInvalid(Child(Master, openTimeout: TimeSpan.FromDays(1) + TimeSpan.FromTicks(1)));
    }

    [Fact]
    public void Open_timeout_out_of_its_range_is_refused_on_a_master_too()
    {
        AssertInvalid(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            OpenTimeout = TimeSpan.Zero,
        });
    }

    // The form of an address (the remarks of ListenUri and MasterUri): the
    // scheme lattice, a host and a port, and nothing else. Validate refuses every other form of a
    // ListenUri and of a MasterUri with InvalidConfiguration, and port 0 in a MasterUri, where the port is
    // the one the master listens at.
    public static IEnumerable<TheoryDataRow<string>> OtherForms =>
    [
        new("another scheme"),
        new("no host"),
        new("no port"),
        new("a path"),
        new("a query"),
        new("a fragment"),
        new("user info"),
    ];

    [Fact]
    public void Address_with_the_scheme_lattice_a_host_and_a_port_is_valid()
    {
        MemoryOnlyMaster(listenUri: new Uri("lattice://127.0.0.1:7400")).Validate();
        MemoryOnlyMaster(listenUri: new Uri("lattice://localhost:7400")).Validate();
        MemoryOnlyMaster(listenUri: new Uri("lattice://127.0.0.1:0")).Validate();
        Child(new Uri("lattice://127.0.0.1:7400")).Validate();
        Child(new Uri("lattice://localhost:7400")).Validate();
    }

    [Theory]
    [MemberData(nameof(OtherForms))]
    public void ListenUri_of_another_form_is_refused(string form)
    {
        AssertInvalid(MemoryOnlyMaster(listenUri: AddressOf(form)));
    }

    [Theory]
    [MemberData(nameof(OtherForms))]
    public void MasterUri_of_another_form_is_refused(string form)
    {
        AssertInvalid(Child(AddressOf(form)));
    }

    [Fact]
    public void MasterUri_with_port_0_is_refused()
    {
        AssertInvalid(Child(new Uri("lattice://127.0.0.1:0")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void Both_addresses_accept_the_first_and_last_ports_a_child_can_use(int port)
    {
        var address = new Uri($"lattice://localhost:{port}");
        MemoryOnlyMaster(address).Validate();
        Child(address).Validate();
    }

    // Every supplied component that can carry a private value has a marker, including the host.
    // The hostless address has no such component, so check the entire rejected text as well.
    public static TheoryData<string> RejectedAddresses =>
    [
        "lattice://urimarkeruser:urimarkerpassword@urimarkerhost:7400",
        "lattice://urimarkerhost:7400?token=urimarkerquery",
        "lattice://urimarkerhost:7400#urimarkerfragment",
        "lattice://urimarkerhost:7400/urimarkerpath",
        "urimarkerrelative",
        "urimarkerscheme://urimarkerhost:7400",
        "lattice://urimarkerhost",
        "lattice:///",
    ];

    [Theory]
    [MemberData(nameof(RejectedAddresses))]
    public void An_invalid_ListenUri_reports_the_required_form_without_disclosing_the_address(string text)
    {
        var options = MemoryOnlyMaster(new Uri(text, UriKind.RelativeOrAbsolute));
        var error = Assert.Throws<LatticeException>(options.Validate);
        AssertAddressError(error, text, nameof(options.ListenUri), "0");
    }

    [Theory]
    [MemberData(nameof(RejectedAddresses))]
    [InlineData("lattice://urimarkerhost:0")]
    public void An_invalid_MasterUri_reports_the_required_form_without_disclosing_the_address(string text)
    {
        var options = Child(new Uri(text, UriKind.RelativeOrAbsolute));
        var error = Assert.Throws<LatticeException>(options.Validate);
        AssertAddressError(error, text, nameof(options.MasterUri), "1");
    }

    [Fact]
    public void Creating_a_database_does_not_disclose_a_rejected_address()
    {
        const string Text = "lattice://urimarkeruser:urimarkerpassword@urimarkerhost:7400";
        var options = Child(new Uri(Text));
        var error = Assert.Throws<LatticeException>(() => LatticeDatabase.Create(options));
        AssertAddressError(error, Text, nameof(options.MasterUri), "1");
    }

    private static void AssertAddressError(LatticeException error, string text, string option, string firstPort)
    {
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, error.Error);
        var diagnostic = error.ToString();
        Assert.DoesNotContain("urimarker", diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(text, diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(option, error.Message, StringComparison.Ordinal);
        Assert.Contains("lattice://host:port", error.Message, StringComparison.Ordinal);
        Assert.Contains(firstPort, error.Message, StringComparison.Ordinal);
        Assert.Contains("65535", error.Message, StringComparison.Ordinal);
    }

    private static Uri AddressOf(string form) => form switch
    {
        "another scheme" => new Uri("tcp://127.0.0.1:7400"),
        "no host" => new Uri("lattice:///"),
        "no port" => new Uri("lattice://127.0.0.1"),
        "a path" => new Uri("lattice://127.0.0.1:7400/database"),
        "a query" => new Uri("lattice://127.0.0.1:7400?database=users"),
        "a fragment" => new Uri("lattice://127.0.0.1:7400#users"),
        "user info" => new Uri("lattice://admin@127.0.0.1:7400"),
        _ => throw new ArgumentOutOfRangeException(nameof(form), form, "No such form of an address."),
    };

    private static LatticeDatabaseOptions MemoryOnlyMaster(Uri listenUri) =>
        new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            ListenUri = listenUri,
        };

    private static LatticeDatabaseOptions MemoryOnlyMaster(long? memoryLimit) =>
        new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            MemoryLimit = memoryLimit,
        };

    private static LatticeDatabaseOptions MemoryOnlyMaster(long? readMemoryLimit, TimeSpan? readTimeLimit) =>
        new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            ReadMemoryLimit = readMemoryLimit,
            ReadTimeLimit = readTimeLimit,
        };

    private static LatticeDatabaseOptions Child(Uri? masterUri, ILatticePersistenceProvider? provider = null, LatticeSchema? schema = null) =>
        new()
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = masterUri,
            PersistenceProvider = provider,
            Schema = schema,
        };

    private static LatticeDatabaseOptions Child(Uri masterUri, TimeSpan openTimeout) =>
        new()
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = masterUri,
            OpenTimeout = openTimeout,
        };

    private static void AssertInvalid(LatticeDatabaseOptions options)
    {
        var exception = Assert.Throws<LatticeException>(options.Validate);
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, exception.Error);
    }
}
