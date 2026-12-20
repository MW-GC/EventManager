using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using Microsoft.FluentUI.AspNetCore.Components;
using MW_GC.EventManager.Web.Pages;

namespace MW_GC.EventManager.Web.Tests;

// #306: the "Close votes automatically" switch on the Settings page, under Automation, with its one-line hint; it is
// read from the settings, sent on save apart from Automation, and shown again from the save's answer.
[TestClass]
public sealed class SettingsCloseVoteTests : SettingsPageFixture
{
    private const string Label = "Close votes automatically";

    private static IElement CloseVoteSwitch(IRenderedComponent<Settings> page) =>
        page.FindAll("fluent-switch").Single(s => s.GetAttribute("aria-label") == Label);

    private static bool CloseVoteOn(IRenderedComponent<Settings> page) => CloseVoteSwitch(page).HasAttribute("current-checked");

    private void StoredWith(bool closeVote, bool automation = false) =>
        api.On(HttpMethod.Get, SettingsPath, () => Answer(closeVote, automation, FirstTag));

    private static HttpResponseMessage Answer(bool closeVote, bool automation, string eTag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                guildId = Guild, announcementChannelId = Announcement, pollChannelId = Poll, automationEnabled = automation,
                closeVoteAutomation = closeVote, tokenStatus = "Set",
            }),
        };
        response.Headers.TryAddWithoutValidation("ETag", eTag);
        return response;
    }

    [TestMethod]
    public void TheSwitch_IsUnderAutomation_OffByDefault_WithItsHint()
    {
        Stored();

        var page = Open();

        Assert.IsFalse(CloseVoteOn(page));
        var switches = page.FindAll("fluent-switch").Select(s => s.GetAttribute("aria-label")).ToList();
        CollectionAssert.AreEqual(new[] { "Automation", Label }, switches, "right under the Automation switch");
        Assert.AreEqual(
            "When on, Event Manager closes each vote once Discord has ended it, checking every 15 minutes, at most 5 at a time, " +
            "and sets the Winner. A vote can always be closed early from the Event's details.",
            page.Find(".close-vote-hint").TextContent.Trim());
    }

    [TestMethod]
    public void AStoredOnSwitch_ShowsOn()
    {
        StoredWith(closeVote: true);

        Assert.IsTrue(CloseVoteOn(Open()));
    }

    [TestMethod]
    public async Task Save_SendsTheSwitch_ApartFromAutomation_AndShowsTheSavedValue()
    {
        StoredWith(closeVote: false, automation: true);
        api.On(HttpMethod.Put, SettingsPath, () => Answer(closeVote: true, automation: true, SecondTag));
        var page = Open();

        await CloseVoteSwitch(page).TriggerEventAsync("onswitchcheckedchange", new CheckboxChangeEventArgs { Checked = true });
        await SaveIds(page);

        using var body = JsonDocument.Parse(Assert.ContainsSingle(api.Bodies(HttpMethod.Put, SettingsPath))!);
        Assert.AreEqual((true, true), (body.RootElement.GetProperty("closeVoteAutomation").GetBoolean(), body.RootElement.GetProperty("automationEnabled").GetBoolean()));
        page.WaitForAssertion(() => Assert.Contains("Settings saved.", page.Markup));
        Assert.IsTrue(CloseVoteOn(page));
        Assert.IsTrue(AutomationOn(page));
    }

    [TestMethod]
    public async Task TurningItOff_SendsFalse()
    {
        StoredWith(closeVote: true);
        api.On(HttpMethod.Put, SettingsPath, () => Answer(closeVote: false, automation: false, SecondTag));
        var page = Open();

        await CloseVoteSwitch(page).TriggerEventAsync("onswitchcheckedchange", new CheckboxChangeEventArgs { Checked = false });
        await SaveIds(page);

        using var body = JsonDocument.Parse(Assert.ContainsSingle(api.Bodies(HttpMethod.Put, SettingsPath))!);
        Assert.IsFalse(body.RootElement.GetProperty("closeVoteAutomation").GetBoolean());
        page.WaitForAssertion(() => Assert.IsFalse(CloseVoteOn(page)));
    }
}
