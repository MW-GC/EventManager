using System.Net;
using System.Text.Json;
using Bunit;
using Microsoft.FluentUI.AspNetCore.Components;
using MW_GC.EventManager.Web.Layout;
using MW_GC.EventManager.Web.Services;

namespace MW_GC.EventManager.Web.Tests;

// The Settings page's write-only bot token (#304): never prefilled, a password field, "Token set" or "No token",
// Replace and Clear, the pasted value dropped from the page once its save returns, its own form apart from the ids;
// the Web client's routes; and the Settings nav link.
[TestClass]
public sealed class SettingsTokenTests : SettingsPageFixture
{
    [TestMethod]
    public void NoTokenStored_ShowsNoToken_AndAnEmptyPasswordField()
    {
        Stored(tokenSet: false);

        var page = Open();

        Assert.AreEqual("No token", TokenStatus(page));
        Assert.AreEqual("password", TokenField(page).GetAttribute("type"));
        Assert.IsTrue(string.IsNullOrEmpty(TokenField(page).GetAttribute("value")));
    }

    [TestMethod]
    public void ATokenStored_ShowsTokenSet_WithReplaceAndClear_AndNoField()
    {
        Stored(tokenSet: true);

        var page = Open();

        Assert.AreEqual("Token set", TokenStatus(page));
        Assert.IsEmpty(page.FindAll("#discord-token"));
        Assert.IsNotNull(page.Button("Replace"));
        Assert.IsNotNull(page.Button("Clear"));
    }

    [TestMethod]
    public async Task SavingAToken_SendsItOnceToTheTokenRoute_ShowsTokenSet_AndDropsItFromThePage()
    {
        Stored(tokenSet: false);
        api.Status(HttpMethod.Put, TokenPath, HttpStatusCode.NoContent);
        var page = Open();

        await SaveToken(page, $" {Token} ");

        page.WaitForAssertion(() => Assert.AreEqual("Token set", TokenStatus(page)));
        using var body = JsonDocument.Parse(Assert.ContainsSingle(api.Bodies(HttpMethod.Put, TokenPath))!);
        Assert.AreEqual(Token, body.RootElement.GetProperty("token").GetString());
        Assert.AreEqual("", page.Instance.PendingToken);
        Assert.DoesNotContain(Token, page.Markup);
        Assert.AreEqual(0, api.Count(HttpMethod.Put, SettingsPath), "the token form never saves the ids");
    }

    [TestMethod]
    public async Task AFailedTokenSave_ShowsTheMessage_AndStillDropsThePastedValue()
    {
        Stored(tokenSet: false);
        api.Status(HttpMethod.Put, TokenPath, HttpStatusCode.BadRequest, "That is not a Discord bot token.");
        var page = Open();

        await SaveToken(page, Token);

        page.WaitForAssertion(() => Assert.Contains("The token was not saved. That is not a Discord bot token. Paste it again.", page.Markup));
        Assert.AreEqual("No token", TokenStatus(page));
        Assert.AreEqual("", page.Instance.PendingToken);
        Assert.DoesNotContain(Token, page.Markup);
    }

    [TestMethod]
    public async Task SavingAnEmptyToken_SendsNothing_AndAsksForIt()
    {
        Stored(tokenSet: false);
        var page = Open();

        await SaveToken(page, "   ");

        Assert.AreEqual(0, api.Count(HttpMethod.Put, TokenPath));
        Assert.Contains("Paste the bot token first.", page.Markup);
    }

    [TestMethod]
    public async Task SubmittingTheIdsForm_NeverSendsTheToken()
    {
        Stored(tokenSet: false);
        api.On(HttpMethod.Put, SettingsPath, () => SettingsAnswer(Guild, Announcement, Poll, false, false, "W/\"2\""));
        var page = Open();

        await TokenField(page).InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = Token });
        await SaveIds(page);

        Assert.AreEqual(0, api.Count(HttpMethod.Put, TokenPath));
        Assert.DoesNotContain(Token, Assert.ContainsSingle(api.Bodies(HttpMethod.Put, SettingsPath))!);
    }

    [TestMethod]
    public async Task Replace_ShowsAnEmptyField_AndCancelGoesBack()
    {
        Stored(tokenSet: true);
        var page = Open();

        await page.Button("Replace").ClickAsync(new());

        Assert.IsTrue(string.IsNullOrEmpty(TokenField(page).GetAttribute("value")));
        await page.Find(".discord-token").Button("Cancel").ClickAsync(new());
        Assert.IsEmpty(page.FindAll("#discord-token"));
        Assert.AreEqual("Token set", TokenStatus(page));
    }

    [TestMethod]
    public async Task Clear_AsksFirst_ThenDeletesTheToken_AndShowsNoToken()
    {
        Stored(tokenSet: true);
        api.Status(HttpMethod.Delete, TokenPath, HttpStatusCode.NoContent);
        var page = Open();

        await page.Button("Clear").ClickAsync(new());
        Assert.AreEqual(0, api.Count(HttpMethod.Delete, TokenPath), "nothing is deleted before the answer");
        await page.ConfirmAsync("Clear");

        page.WaitForAssertion(() => Assert.AreEqual("No token", TokenStatus(page)));
        Assert.AreEqual(1, api.Count(HttpMethod.Delete, TokenPath));
    }

    [TestMethod]
    public async Task TheClient_SendsEachCallToItsRoute()
    {
        var recorder = new StubApiHandler();
        var client = new DiscordSettingsClient(recorder.Client());

        await client.GetAsync();
        await client.SaveAsync(new MW_GC.EventManager.Shared.Models.DiscordSettings(), FirstTag);
        await client.SaveTokenAsync(Token);
        await client.ClearTokenAsync();
        await client.CheckAsync();

        CollectionAssert.AreEqual(new[]
        {
            "GET /api/discord/settings", "PUT /api/discord/settings", "PUT /api/discord/token", "DELETE /api/discord/token", "POST /api/discord/check",
        }, recorder.Requests.Select(r => $"{r.Method} {r.Path}").ToList());
        // Only the settings save carries If-Match; the token goes in a body, never in a URL.
        Assert.AreEqual(FirstTag, Assert.ContainsSingle(recorder.IfMatches(HttpMethod.Put, SettingsPath)));
        Assert.IsNull(Assert.ContainsSingle(recorder.IfMatches(HttpMethod.Put, TokenPath)));
        Assert.IsFalse(recorder.Requests.Any(r => r.Path.Contains(Token, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void TheNavMenu_HasSettingsAfterStats_BehindItsOwnDivider()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddFluentUIComponents();

        var layout = context.Render<MainLayout>();

        var menu = layout.Find("fluent-nav-menu, .fluent-nav-menu, nav");
        var items = menu.QuerySelectorAll("a[href], fluent-divider, hr, [role=separator]")
            .Select(e => e.HasAttribute("href") ? e.GetAttribute("href") : "divider").ToList();
        var stats = items.IndexOf("/stats");
        Assert.IsGreaterThanOrEqualTo(0, stats, string.Join(", ", items));
        CollectionAssert.AreEqual(new[] { "/stats", "divider", "/settings" }, items.Skip(stats).Take(3).ToList(), string.Join(", ", items));
    }
}
