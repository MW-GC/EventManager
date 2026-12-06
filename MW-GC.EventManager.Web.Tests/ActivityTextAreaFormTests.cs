using Bunit;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Web.Pages;
using static MW_GC.EventManager.Web.Tests.PageActions;

namespace MW_GC.EventManager.Web.Tests;

// #292: in a browser, Fluent 4.x's text area clicks its form's submit button on Enter, so the Activity dialog's three
// text areas name a form that does not exist and have no form to submit. bUnit runs no browser, so it cannot raise
// that Enter; these tests pin the attribute on what the dialog renders, on Add and on a later Edit. The Enter
// behaviour itself is proven by the Playwright flows in the #292 PR.
[TestClass]
public sealed class ActivityTextAreaFormTests : IDisposable
{
    // Placeholders tell the three text areas apart, in the order the dialog shows them.
    private static readonly string[] TextAreas =
    [
        "Brief description of the activity...",
        "Rules for this activity...",
        "What's needed to set up this activity..."
    ];

    private readonly StubApiHandler api = new();
    private readonly PageHarness harness;
    private readonly GameEntity kart = new() { Name = "Kart" };
    private readonly ActivityEntity race;

    public ActivityTextAreaFormTests()
    {
        race = new ActivityEntity { Name = "Race", GameId = kart.Id, Description = "Three laps", Rules = "No shortcuts", SetupRequirements = "Two controllers" };
        api.Json(HttpMethod.Get, "/api/games", new[] { kart })
           .Json(HttpMethod.Get, "/api/activities", new[] { race })
           .Json(HttpMethod.Get, "/api/themes", Array.Empty<ThemeEntity>())
           .Json(HttpMethod.Get, "/api/holidays", Array.Empty<HolidayEntity>());
        harness = new PageHarness(api);
    }

    public void Dispose() => harness.Dispose();

    [TestMethod]
    public async Task AddDialog_EveryActivityTextArea_NamesAFormThatDoesNotExist()
    {
        var page = Open();

        await page.Button("Add Activity").ClickAsync(new());

        AssertEveryTextAreaHasNoForm(page);
    }

    // A second dialog is a new render of the fields, so the attribute must come back with them, not only once.
    [TestMethod]
    public async Task EditDialog_AfterAddWasClosed_EveryActivityTextArea_StillNamesAFormThatDoesNotExist()
    {
        var page = Open();
        await page.Button("Add Activity").ClickAsync(new());
        await page.FormDialog().Button("Cancel").ClickAsync(new());
        Assert.IsFalse(page.HasFormDialog());

        await RowButton(page, "Race", "Edit").ClickAsync(new());

        Assert.AreEqual("Edit Activity", page.DialogTitle());
        AssertEveryTextAreaHasNoForm(page);
    }

    private IRenderedComponent<Activities> Open()
    {
        var page = harness.Render<Activities>();
        page.WaitForRows(1);
        return page;
    }

    // Each text area names a form id, and no element in the page carries that id, so it has no form owner.
    private static void AssertEveryTextAreaHasNoForm(IRenderedComponent<Activities> page)
    {
        var dialog = page.FormDialog();
        Assert.IsNotNull(dialog.QuerySelector("form"), "The dialog's fields sit in a form, which is what Fluent submits.");
        var areas = dialog.QuerySelectorAll("fluent-text-area").ToList();
        CollectionAssert.AreEqual(TextAreas, areas.Select(a => a.GetAttribute("placeholder")).ToList());
        foreach (var area in areas)
        {
            var form = area.GetAttribute("form");
            var name = area.GetAttribute("placeholder");
            Assert.IsFalse(string.IsNullOrWhiteSpace(form), $"The text area '{name}' names no form, so Enter in it submits the dialog.");
            Assert.IsEmpty(page.FindAll($"[id='{form}']"), $"The text area '{name}' names the form id '{form}', which exists.");
        }
    }
}
