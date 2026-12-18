namespace Moltaro.Lattice.Tests.ReadsAndWrites.Operations;

public sealed class OperationContractTests
{
    private const string IdText = "fedcba9876543210-7fffffffffffffff-3d4d70e8cbab459caea53aa9dac67171";

    [Fact]
    public void Identity_round_trips_as_text_and_distinguishes_history_generation_and_value()
    {
        var id = LatticeOperationId.Parse(IdText);
        Assert.True(id.IsValid);
        Assert.Equal(IdText, id.ToString());
        Assert.True(LatticeOperationId.TryParse(id.ToString(), out var copy));
        Assert.True(id == copy);
        Assert.Equal(id.GetHashCode(), copy.GetHashCode());
        Assert.True(id.Equals((object)copy));
        Assert.True(id != LatticeOperationId.Parse("1" + IdText[1..]));
        Assert.NotEqual(id, LatticeOperationId.Parse(IdText[..17] + "1" + IdText[18..]));
        Assert.NotEqual(id, LatticeOperationId.Parse(IdText[..^1] + "2"));
    }

    [Fact]
    public void The_generation_of_an_id_is_the_one_its_text_carries_and_the_default_has_none()
    {
        Assert.Equal(long.MaxValue, LatticeOperationId.Parse(IdText).Generation);
        Assert.Equal(0, default(LatticeOperationId).Generation);
    }

    [Fact]
    public async Task An_invalid_id_cannot_be_used_for_lookup_or_retry()
    {
        Assert.False(default(LatticeOperationId).IsValid);
        Assert.Empty(default(LatticeOperationId).ToString());
        Assert.False(LatticeOperationId.TryParse(null, out _));
        foreach (var invalid in new[]
        {
            "", IdText[..^1], IdText + "0", " " + IdText[1..], IdText.Replace('-', '.'),
            new string('0', 16) + IdText[16..], IdText[..17] + new string('0', 16) + IdText[33..],
            IdText[..17] + "8" + IdText[18..], IdText[..34] + new string('0', 32), IdText[..^1] + "z",
            IdText[..15] + '\0' + IdText[16..], IdText[..32] + '\0' + IdText[33..], IdText[..^1] + '\0',
        })
        {
            Assert.False(LatticeOperationId.TryParse(invalid, out var failed));
            Assert.Equal(default, failed);
            Assert.Throws<FormatException>(() => LatticeOperationId.Parse(invalid));
        }

        Assert.Throws<ArgumentException>(() => LatticeSession.ForRetry(default));
        await using var master = await TestDatabases.OpenMasterAsync();
        Assert.Throws<ArgumentException>(() => { _ = master.GetOperationStatusAsync(default); });
    }

    [Fact]
    public void A_retry_shares_the_incoming_session_position_in_both_directions()
    {
        var id = LatticeOperationId.Parse(IdText);
        var fresh = LatticeSession.ForRetry(id);
        Assert.Null(fresh.MinPosition);
        Assert.Null(fresh.SynchronizationTimeout);

        var start = LatticePosition.Parse("fedcba9876543210-1");
        var session = new LatticeSession(start) { SynchronizationTimeout = TimeSpan.FromSeconds(4) };
        var repeat = LatticeSession.ForRetry(id, session);
        Assert.NotSame(session, repeat);
        Assert.Equal(session.SynchronizationTimeout, repeat.SynchronizationTimeout);
        Assert.Equal(start, repeat.MinPosition);

        var second = TestData.Ahead(start);
        var third = TestData.Ahead(second);
        repeat.Advance(second);
        Assert.Equal(second, session.MinPosition);
        session.Advance(third);
        repeat.Advance(start);
        Assert.Equal(third, repeat.MinPosition);
        Assert.Equal(third, session.MinPosition);
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master)]
    [InlineData(LatticeRoleEnum.Child)]
    public void Retention_and_admission_allow_one_tick_through_one_day(LatticeRoleEnum role)
    {
        var defaults = new LatticeDatabaseOptions();
        Assert.Equal(TimeSpan.FromMinutes(15), defaults.OperationRetention);
        Assert.Equal(TimeSpan.FromMinutes(20), defaults.OperationAdmissionTimeout);
        Assert.Null(defaults.OperationSubmitting);

        const long day = TimeSpan.TicksPerDay;
        foreach (var ticks in new[] { -1, 0, 1, day - 1, day, day + 1 })
        {
            var value = TimeSpan.FromTicks(ticks);
            foreach (var options in new[] { Options(value, defaults.OperationAdmissionTimeout), Options(defaults.OperationRetention, value) })
            {
                if (ticks is > 0 and <= day)
                {
                    options.Validate();
                }
                else
                {
                    TestData.ExpectError(LatticeErrorEnum.InvalidConfiguration, options.Validate);
                    TestData.ExpectError(LatticeErrorEnum.InvalidConfiguration, () => LatticeDatabase.Create(options));
                }
            }
        }

        LatticeDatabaseOptions Options(TimeSpan retention, TimeSpan wait) => new()
        {
            Role = role,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = role == LatticeRoleEnum.Master ? TestData.Schema : null,
            MasterUri = role == LatticeRoleEnum.Child ? new Uri("lattice://127.0.0.1:7400") : null,
            OperationRetention = retention,
            OperationAdmissionTimeout = wait,
        };
    }
}
