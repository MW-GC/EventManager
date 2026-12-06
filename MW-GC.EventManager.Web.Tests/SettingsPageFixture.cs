using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using MW_GC.EventManager.Web.Pages;
using MW_GC.EventManager.Web.Services;

namespace MW_GC.EventManager.Web.Tests;

// The Settings page (#304) rendered with bUnit against a stub API: SettingsPageTests and SettingsTokenTests. Its own
// small context (Fluent UI, the Discord client and FocusReturn over the stub), so PageHarness stays as it is.
public abstract class SettingsPageFixture : IDisposable
{
    protected const string SettingsPath = "/api/discord/settings";
    protected const string TokenPath = "/api/discord/token";
    protected const string CheckPath = "/api/discord/check";
    protected const string Guild = "111111111111111111";
    protected const string Announcement = "222222222222222222";
    protected const string Poll = "333333333333333333";
    // Azure Table Storage tags are weak and carry quotes; they must reach If-Match as read.
    protected const string FirstTag = "W/\"datetime'2026-12-06T10%3A00%3A00.0000000Z'\"";
    protected const string SecondTag = "W/\"datetime'2026-12-06T11%3A00%3A00.0000000Z'\"";
    protected const string Token = "MTk4NjIy.PAGE-LEAK_token.secretPart0123";

    internal readonly StubApiHandler api = new();
    private readonly BunitContext _context = new();

    protected SettingsPageFixture()
    {
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
        _context.Services.AddFluentUIComponents();
        _context.Services.AddSingleton(new DiscordSettingsClient(api.Client()));
        _context.Services.AddScoped<FocusReturn>();
    }

    public void Dispose() => _context.Dispose();

    // The API's answer for the settings: the body and, for a stored row, the ETag header.
    protected static HttpResponseMessage SettingsAnswer(string guild, string announcement, string poll, bool automation, bool tokenSet, string? eTag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                guildId = guild, announcementChannelId = announcement, pollChannelId = poll, automationEnabled = automation,
                tokenStatus = tokenSet ? "Set" : "NotSet",
            })
        };
        if (eTag is not null) response.Headers.TryAddWithoutValidation("ETag", eTag);
        return response;
    }

    protected void Stored(string guild = Guild, string announcement = Announcement, string poll = Poll, bool automation = false,
        bool tokenSet = false, string? eTag = FirstTag) =>
        api.On(HttpMethod.Get, SettingsPath, () => SettingsAnswer(guild, announcement, poll, automation, tokenSet, eTag));

    protected IRenderedComponent<Settings> Open()
    {
        var page = _context.Render<Settings>();
        page.WaitForAssertion(() => Assert.IsTrue(page.FindAll("#discord-GuildId").Count > 0 || page.PageAlerts().Count > 0));
        return page;
    }

    protected static IElement Field(IRenderedComponent<Settings> page, string field) => page.Find($"#discord-{field}");

    protected static string? Value(IRenderedComponent<Settings> page, string field) => Field(page, field).GetAttribute("value");

    protected static Task Type(IRenderedComponent<Settings> page, string field, string text) =>
        Field(page, field).InputAsync(new ChangeEventArgs { Value = text });

    protected static IElement AutomationSwitch(IRenderedComponent<Settings> page) =>
        page.FindAll("fluent-switch").Single(s => s.GetAttribute("aria-label") == "Automation");

    // bUnit renders current-checked only while a switch is on.
    protected static bool AutomationOn(IRenderedComponent<Settings> page) => AutomationSwitch(page).HasAttribute("current-checked");

    protected static Task SwitchAutomation(IRenderedComponent<Settings> page, bool on) =>
        AutomationSwitch(page).TriggerEventAsync("onswitchcheckedchange", new CheckboxChangeEventArgs { Checked = on });

    // Enter in an id field submits this form, as the Save button does. Waits until the save's spinner is gone (after a
    // 409 the button stays disabled on purpose, so "not disabled" would never come).
    protected static async Task SaveIds(IRenderedComponent<Settings> page)
    {
        await page.Find(".discord-ids form").SubmitAsync();
        page.WaitForAssertion(() => Assert.IsNull(page.Find(".discord-ids").Button("Save").QuerySelector("fluent-progress-ring")));
    }

    protected static IElement TokenField(IRenderedComponent<Settings> page) => page.Find("#discord-token");

    protected static string TokenStatus(IRenderedComponent<Settings> page) => page.Find(".token-status").TextContent.Trim();

    // Enter in the token field submits the token's own form.
    protected static async Task SaveToken(IRenderedComponent<Settings> page, string token)
    {
        await TokenField(page).InputAsync(new ChangeEventArgs { Value = token });
        await page.Find(".discord-token form").SubmitAsync();
    }

    // The messages under one id field.
    protected static List<string> FieldAlerts(IRenderedComponent<Settings> page, string field) => Field(page, field).ParentElement!.Alerts();
}
