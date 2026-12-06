using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;
using static MW_GC.EventManager.E2ETests.BrowserSession;

namespace MW_GC.EventManager.E2ETests;

/// <summary>
/// The Settings page (#304) in a real browser, reached through its nav link. The Discord settings are one row for the
/// whole app, so this flow changes nothing: it reads the page and runs the connection check, which reads Discord
/// through the API and answers with named steps whatever is stored (no token, or Discord out of reach, are steps
/// that fail with a message, never a crash).
/// </summary>
[TestClass]
public sealed class SettingsFlows
{
    private static readonly LocatorAssertionsToBeVisibleOptions Visible = new() { Timeout = UiTimeoutMs };

    [TestMethod]
    public Task SettingsNavLink_OpensThePage_TheTokenFieldIsWriteOnly_AndTheCheckListsItsSteps() => RunAsync(async session =>
    {
        var page = session.Page;
        await session.OpenEventsPageAsync();

        await page.GetByRole(AriaRole.Link, new() { Name = "Settings", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Settings", Level = 1, Exact = true })).ToBeVisibleAsync(Visible);
        await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Server id", Exact = true })).ToBeVisibleAsync(Visible);

        // Either the empty password field (no token) or the status with Replace and Clear (a token is stored).
        var status = page.Locator(".token-status");
        await Expect(status).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^(Token set|No token)$"), new() { Timeout = UiTimeoutMs });
        if (await status.InnerTextAsync() == "No token")
        {
            var field = page.Locator("fluent-text-field#discord-token");
            await Expect(field).ToHaveAttributeAsync("type", "password", new() { Timeout = UiTimeoutMs });
            await Expect(field.Locator("input")).ToHaveValueAsync("", new() { Timeout = UiTimeoutMs });
        }

        await session.Button("Check connection").ClickAsync();
        var steps = page.Locator(".check-step");
        await Expect(steps).ToHaveCountAsync(8, new() { Timeout = UiTimeoutMs });
        await Expect(steps.First).ToContainTextAsync("Token present", new() { Timeout = UiTimeoutMs });
        await Expect(page.GetByText("Something went wrong on this page.")).ToHaveCountAsync(0);
    });
}
