using Jellyfin.Plugin.EpisodeHistory.Services;
using Xunit;

namespace EpisodeHistory.Tests;

public class TitlePartsTests
{
    [Fact]
    public void A_joined_two_part_title_gives_each_part()
    {
        var parts = Airings.TitleParts("It's a Wonderful Christmas Carol: Part One; It's a Wonderful Christmas Carol: Part Two");
        Assert.Equal(2, parts.Count);
        Assert.Contains(Jellyfin.Plugin.EpisodeHistory.History.EpisodeIdentity.Normalize("It's a Wonderful Christmas Carol: Part Two"), parts);
        Assert.Single(Airings.TitleParts("Woodstone Royale"));
        Assert.Empty(Airings.TitleParts(null));
    }
}
