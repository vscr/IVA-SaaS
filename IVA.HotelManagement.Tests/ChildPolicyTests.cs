using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChildPolicyTests
{
    [Fact]
    public void BandsChargePerNightAndRejectAgesOutsidePolicy()
    {
        var (policy, error) = ChildPolicy.Create([
            new ChildBand(6, ChildFeeKind.Free, 0),
            new ChildBand(11, ChildFeeKind.Percent, 50),
            new ChildBand(14, ChildFeeKind.Fixed, 300)
        ]);

        Assert.Null(error);
        Assert.NotNull(policy);
        Assert.Equal(1200m, policy.Fee([4, 9, 13], 200m, 3));
        Assert.Null(policy.ValidateAgesTr([4, 9, 13], 3));
        Assert.NotNull(policy.ValidateAgesTr([4, 15], 2));
        Assert.NotNull(policy.ValidateAgesTr([4], 2));
        Assert.Equal("6:free;11:percent:50;14:fixed:300", policy.Serialize());
        Assert.Equal(policy.Serialize(), ChildPolicy.TryParse(policy.Serialize())?.Serialize());
    }

    [Fact]
    public void LegacyInclusiveAgeAndInvalidBandsHaveSafeFallback()
    {
        var legacy = ChildPolicy.FromSettings(new Dictionary<string, string?>
        {
            [ChildPolicy.LegacyMaxAgeKey] = "12"
        });
        Assert.Equal(12, legacy.MaxChildAge);
        Assert.Equal(0m, legacy.Fee([12], 100m, 2));

        var malformed = ChildPolicy.FromSettings(new Dictionary<string, string?>
        {
            [ChildPolicy.BandsKey] = "9:fixed:-10",
            [ChildPolicy.LegacyMaxAgeKey] = "12"
        });
        Assert.Equal(12, malformed.MaxChildAge);
        Assert.Null(ChildPolicy.Create([new ChildBand(8, ChildFeeKind.Free, 0),
            new ChildBand(7, ChildFeeKind.Fixed, 100)]).Policy);
    }

    [Fact]
    public void MultiRoomDistributionPreservesEveryoneAndRespectsSeparateLimits()
    {
        DistributionRoom[] rooms = [new(1, 2, 2, 1), new(2, 2, 2, 2)];
        var allocation = GuestDistribution.Distribute(rooms, 3, 3);
        Assert.NotNull(allocation);
        Assert.Equal(3, allocation.Sum(r => r.GuestCount));
        Assert.Equal(3, allocation.Sum(r => r.ChildCount));
        Assert.Equal(new[] { 1, 2 }, allocation.Select(r => r.ChildCount));
        var ages = ChildPolicy.SplitAges([3, 8, 12], allocation.Select(r => r.ChildCount).ToList());
        Assert.Equal(new[] { 3 }, ages[0]);
        Assert.Equal(new[] { 8, 12 }, ages[1]);

        Assert.Null(GuestDistribution.Distribute(rooms, 5, 0));
        Assert.Null(GuestDistribution.Distribute(rooms, 3, 4));
        Assert.Null(GuestDistribution.Distribute(rooms, 1, 1));
    }
}
