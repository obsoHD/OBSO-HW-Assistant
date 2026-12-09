using Obso.HwAssistant.Sdk;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class GameThemeTests
{
    [Theory]
    [InlineData("eldenring.exe", "eldenring")]
    [InlineData("EldenRing", "eldenring")]
    [InlineData(@"C:\Games\Elden Ring\EldenRing.EXE", "eldenring")]
    [InlineData("D:/Steam/common/cs2.exe", "cs2")]
    [InlineData("  Game.exe  ", "game")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData(@"C:\Games\", null)]
    [InlineData("bad|name", null)]
    public void Keys_are_lower_case_exe_names_without_paths(string? exe, string? key) =>
        Assert.Equal(key, GameThemes.Key(exe));

    [Fact]
    public void Settings_map_is_normalised_and_case_insensitive()
    {
        var map = GameThemes.Normalize(new Dictionary<string, string>
        {
            ["EldenRing.exe"] = "obso-ember",
            [@"C:\x\Cs2.exe"] = "neon",
            ["bad|key"] = "x",
            ["empty"] = "",
        });
        Assert.Equal(2, map.Count);
        Assert.Equal("obso-ember", map["ELDENRING"]);
        Assert.Equal("neon", map["cs2"]);
        Assert.Empty(GameThemes.Normalize(null));
    }

    [Fact]
    public void A_game_shows_its_theme_while_it_runs()
    {
        var o = new GameThemeOverride();
        Assert.Null(o.Update(null, null));
        Assert.Equal("ember", o.Update("eldenring", "ember"));
        Assert.Equal("ember", o.Update("eldenring", "ember"));
        Assert.Null(o.Update(null, null)); // game closed: back to the user's theme
    }

    [Fact]
    public void An_explicit_pick_wins_until_the_game_exits()
    {
        var o = new GameThemeOverride();
        Assert.Equal("ember", o.Update("eldenring", "ember"));
        o.UserPicked();
        Assert.Null(o.Update("eldenring", "ember"));
        Assert.Null(o.Update("EldenRing", "ember")); // same game
        Assert.Null(o.Update(null, null)); // exits
        Assert.Equal("ember", o.Update("eldenring", "ember")); // next session: the game theme again
    }

    [Fact]
    public void An_explicit_pick_ends_when_another_game_starts()
    {
        var o = new GameThemeOverride();
        o.Update("eldenring", "ember");
        o.UserPicked();
        Assert.Equal("neon", o.Update("cs2", "neon"));
    }

    [Fact]
    public void Setting_a_theme_for_the_running_game_ends_an_explicit_pick()
    {
        var o = new GameThemeOverride();
        o.Update("eldenring", "ember");
        o.UserPicked();
        Assert.Null(o.Update("eldenring", "ember"));
        o.GameThemeSet("cs2"); // another game: the pick still holds
        Assert.Null(o.Update("eldenring", "ember"));
        o.GameThemeSet("EldenRing");
        Assert.Equal("neon", o.Update("eldenring", "neon")); // the new mapping applies at once
    }

    [Fact]
    public void A_pick_with_no_game_running_does_not_hide_the_next_game()
    {
        var o = new GameThemeOverride();
        o.UserPicked();
        Assert.Equal("ember", o.Update("eldenring", "ember"));
    }
}

public class ReleaseVersionTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("V1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("v1.2.3-beta.1", "1.2.3")]
    [InlineData("1.2.3+build.5", "1.2.3")]
    [InlineData("1.2.3.4", "1.2.3")]
    [InlineData(" v0.3.0 ", "0.3.0")]
    [InlineData("latest", null)]
    [InlineData("v", null)]
    [InlineData("1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Tags_parse_as_major_minor_patch(string? tag, string? expected) =>
        Assert.Equal(expected, ReleaseVersion.ParseTag(tag)?.ToString(3));

    [Theory]
    [InlineData("1.0.0", "0.2.0", true)]
    [InlineData("0.2.1", "0.2.0", true)]
    [InlineData("0.2.0", "0.2.0", false)]
    [InlineData("0.1.9", "0.2.0", false)]
    [InlineData("0.2.0.9", "0.2.0", false)] // revision is ignored
    public void Only_a_higher_version_is_newer(string latest, string current, bool newer) =>
        Assert.Equal(newer, ReleaseVersion.IsNewer(Version.Parse(latest), Version.Parse(current)));

    [Fact]
    public void A_build_version_without_patch_compares_as_patch_zero() =>
        Assert.False(ReleaseVersion.IsNewer(new Version(0, 2, 0), new Version(0, 2)));
}
