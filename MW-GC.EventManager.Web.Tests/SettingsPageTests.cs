using System.Net;
using System.Text.Json;
using Bunit;

namespace MW_GC.EventManager.Web.Tests;

// The Settings page's ids, Automation switch and connection check (#304): load, save with the ETag as If-Match,
// the id rule under each field, the 409 message with Reload, and the step list.
[TestClass]
public sealed class SettingsPageTests : SettingsPageFixture
{
    [TestMethod]
    public void TheSavedSettingsShowInTheirFields_AutomationOffByDefault()
    {
        Stored();

        var page = Open();

        Assert.AreEqual((Guild, Announcement, Poll), (Value(page, "GuildId"), Value(page, "AnnouncementChannelId"), Value(page, "PollChannelId")));
        Assert.IsFalse(AutomationOn(page));
        StringAssert.Contains(page.Find(".automation-hint").TextContent, "once the Event is 7 days away or closer");
        StringAssert.Contains(page.Find(".automation-hint").TextContent,
            "It also finishes a post that was left incomplete, every 15 minutes while the Event is 25 hours to 7 days away.");
        Assert.IsEmpty(page.FindAll("textarea"), "no textarea on this page (#292)");
        Assert.IsEmpty(page.FindAll("fluent-text-area"), "no textarea on this page (#292)");
    }

    [TestMethod]
    public void AFailedLoad_ShowsTheMessageWithRetry()
    {
        api.Status(HttpMethod.Get, SettingsPath, HttpStatusCode.ServiceUnavailable);

        var page = Open();

        Assert.AreEqual("Settings could not be loaded. The server had a problem (HTTP 503). Try again.", Assert.ContainsSingle(page.PageAlerts()));
        Assert.IsNotNull(page.Button("Retry"));
    }

    [TestMethod]
    public async Task Save_SendsEachIdInItsOwnField_TheSwitch_AndTheETagAsIfMatch_ThenShowsTheNewTag()
    {
        Stored(guild: "", announcement: "", poll: "", eTag: FirstTag);
        api.On(HttpMethod.Put, SettingsPath, () => SettingsAnswer(Guild, Announcement, Poll, true, false, SecondTag));
        var page = Open();

        await Type(page, "GuildId", Guild);
        await Type(page, "AnnouncementChannelId", Announcement);
        await Type(page, "PollChannelId", Poll);
        await SwitchAutomation(page, true);
        await SaveIds(page);

        using var body = JsonDocument.Parse(Assert.ContainsSingle(api.Bodies(HttpMethod.Put, SettingsPath))!);
        Assert.AreEqual((Guild, Announcement, Poll, true), (
            body.RootElement.GetProperty("guildId").GetString(), body.RootElement.GetProperty("announcementChannelId").GetString(),
            body.RootElement.GetProperty("pollChannelId").GetString(), body.RootElement.GetProperty("automationEnabled").GetBoolean()));
        Assert.AreEqual(FirstTag, Assert.ContainsSingle(api.IfMatches(HttpMethod.Put, SettingsPath)));
        page.WaitForAssertion(() => Assert.Contains("Settings saved.", page.Markup));

        // The next save sends the tag the first one answered.
        await SaveIds(page);
        CollectionAssert.AreEqual(new[] { FirstTag, SecondTag }, api.IfMatches(HttpMethod.Put, SettingsPath));
    }

    [TestMethod]
    public async Task AFirstSave_SendsNoIfMatch()
    {
        Stored(guild: "", announcement: "", poll: "", eTag: null);
        api.On(HttpMethod.Put, SettingsPath, () => SettingsAnswer(Guild, "", "", false, false, FirstTag));
        var page = Open();

        await Type(page, "GuildId", Guild);
        await SaveIds(page);

        Assert.IsNull(Assert.ContainsSingle(api.IfMatches(HttpMethod.Put, SettingsPath)));
    }

    [TestMethod]
    [DataRow("GuildId", "Server id")]
    [DataRow("AnnouncementChannelId", "Announcement channel id")]
    [DataRow("PollChannelId", "Poll channel id")]
    public async Task AnIdThatIsNotASnowflake_ShowsItsMessageUnderThatField_AndSendsNothing(string field, string label)
    {
        Stored();
        var page = Open();

        await Type(page, field, "12345");
        await SaveIds(page);

        Assert.AreEqual($"{label} must be empty or a Discord id (17 to 20 digits).", Assert.ContainsSingle(FieldAlerts(page, field)));
        Assert.AreEqual("true", Field(page, field).GetAttribute("aria-invalid"), Field(page, field).OuterHtml);
        Assert.AreEqual(0, api.Count(HttpMethod.Put, SettingsPath));
    }

    [TestMethod]
    public async Task ASaveRefusedAs409_ShowsTheConflictMessageAndReload_KeepsTheTypedValue_AndBlocksSave()
    {
        Stored();
        api.Status(HttpMethod.Put, SettingsPath, HttpStatusCode.Conflict, "The request conflicts with the stored data. Reload and try again.");
        var page = Open();

        await Type(page, "GuildId", "999999999999999999");
        await SaveIds(page);

        page.WaitForAssertion(() => Assert.Contains("These settings were changed by someone else. Reload and try again.", page.Markup));
        Assert.AreEqual("999999999999999999", Value(page, "GuildId"));
        Assert.IsTrue(page.Find(".discord-ids").Button("Save").HasAttribute("disabled"));

        await page.Button("Reload").ClickAsync(new());
        page.WaitForAssertion(() => Assert.AreEqual(Guild, Value(page, "GuildId")));
        Assert.IsFalse(page.Find(".discord-ids").Button("Save").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task AFailedSave_ShowsTheMessage_AndKeepsWhatWasTyped()
    {
        Stored();
        api.Offline(HttpMethod.Put, SettingsPath);
        var page = Open();

        await Type(page, "PollChannelId", "999999999999999999");
        await SaveIds(page);

        page.WaitForAssertion(() => Assert.Contains("The settings were not saved. Could not reach the server.", page.Markup));
        Assert.AreEqual("999999999999999999", Value(page, "PollChannelId"));
    }

    [TestMethod]
    public async Task ASecondSubmitWhileASaveRuns_SendsNothing()
    {
        Stored();
        var gate = api.Hold(HttpMethod.Put, SettingsPath, () => SettingsAnswer(Guild, Announcement, Poll, false, false, SecondTag));
        var page = Open();

        var first = page.Find(".discord-ids form").SubmitAsync();
        page.WaitForAssertion(() => Assert.IsTrue(page.Find(".discord-ids").Button("Save").IsBusy()));
        await page.Find(".discord-ids form").SubmitAsync();
        gate.SetResult();
        await first;

        Assert.AreEqual(1, api.Count(HttpMethod.Put, SettingsPath));
    }

    [TestMethod]
    public async Task CheckConnection_ShowsEveryStepWithItsOutcomeAndMessage()
    {
        Stored(tokenSet: true);
        api.Json(HttpMethod.Post, CheckPath, new object[]
        {
            new { name = "Token present", outcome = "Ok", message = "A bot token is stored." },
            new { name = "Token accepted", outcome = "Failed", message = "Discord rejected the bot token (401)." },
            new { name = "Server reachable", outcome = "NotChecked", message = "Needs an accepted token." },
        });
        var page = Open();

        await page.Button("Check connection").ClickAsync(new());

        page.WaitForAssertion(() => Assert.HasCount(3, page.FindAll(".check-step")));
        CollectionAssert.AreEqual(new[]
        {
            "OK Token present: A bot token is stored.",
            "Failed Token accepted: Discord rejected the bot token (401).",
            "Not checked Server reachable: Needs an accepted token.",
        }, page.FindAll(".check-step").Select(s => string.Join(" ", s.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).ToList());
    }

    [TestMethod]
    public async Task ACheckThatCannotRun_ShowsAReadableMessage()
    {
        Stored();
        api.Status(HttpMethod.Post, CheckPath, HttpStatusCode.InternalServerError, "An unexpected error occurred.");
        var page = Open();

        await page.Button("Check connection").ClickAsync(new());

        page.WaitForAssertion(() => Assert.Contains("The check could not run. The server had a problem (HTTP 500). Try again.", page.Markup));
    }
}
