using Discord;

namespace DiscordBot.Tests;

public sealed class MusicDeskRecoveryTests
{
    [Fact]
    public void TrialMembersStaySeparate()
    {
        var access = MusicAccess.Trial(77, 88);
        Assert.Equal(1, access.Member(77));
        Assert.Equal(2, access.Member(88));
        Assert.Equal(0, access.Member(99));
        Assert.True(access.Controls(88, false, 8, 8));
        Assert.False(access.Controls(88, false, 9, 8));
        Assert.False(access.Controls(99, true, 8, 8));
        Assert.Equal(0, MusicAccess.Trial(77).Member(88));
        Assert.Equal(88, MusicAccess.Community(77).Member(88));
    }

    [Fact]
    public void PendingPanelRequiresMatchingControlsAndUniqueMessage()
    {
        var state = new Playing(7, 88, null, null, [], null, 0, 0, .5, Repeat.NONE, false, false, "대기");
        var view = MusicUi.Panel(state, []);
        var key = Guid.NewGuid().ToString("N");
        var first = view.Build("m7:" + key + ":").Components;
        var other = view.Build("m7:" + Guid.NewGuid().ToString("N") + ":").Components;
        var legacy = view.Build("music:").Components;
        Assert.Null(MusicDesk.ChoosePanel([(11, legacy)], false, null));
        Assert.Equal(12UL, MusicDesk.ChoosePanel([(11, legacy), (12, first)], false, null));
        Assert.Equal(12UL, MusicDesk.ChoosePanel([(12, first)], true, key));
        Assert.Throws<InvalidDataException>(() => MusicDesk.ChoosePanel([(11, legacy)], true, key));
        Assert.Throws<InvalidDataException>(() => MusicDesk.ChoosePanel([(12, other)], true, key));
        Assert.Throws<InvalidDataException>(() => MusicDesk.ChoosePanel([(11, first), (12, other)], false, null));
        var incomplete = new MusicView("test", "", [[new KeyButton("search", "검색")]]).Build("m7:" + key + ":");
        Assert.Throws<InvalidDataException>(() => MusicDesk.ChoosePanel([(11, incomplete.Components)], false, null));
    }
}
