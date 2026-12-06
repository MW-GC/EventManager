using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Web.Services;
using static MW_GC.EventManager.Web.Tests.SlotTestData;

namespace MW_GC.EventManager.Web.Tests;

// The customize dialog's slot-planning rules (issue #58), driven through SlotPlanner's public API on the library
// SlotTestData.SlotClump describes (two Games, three Activities, two slots). The shared helpers live in SlotTestData;
// this fixture only hands them its own planner. Classes on it: SlotPlannerTests, SlotPlannerRandomizeTests,
// SlotPlannerUniqueMatchingTests, SlotPlannerPoolTests, SlotPlannerGenerationErrorTests and SlotPlannerAddSlotTests.
public abstract class SlotPlannerFixture
{
    protected readonly Guid gameA, gameB, theme, holiday;
    protected readonly ActivityEntity current, other, replacement;
    // The library the planner reads. Tests change it in place, as the page tests changed the page's lists.
    protected readonly List<GameEntity> games;
    protected readonly List<ActivityEntity> activities;
    // Not readonly: SlotPlanner takes its Random in its constructor, so UseRandom, and
    // SlotPlannerUniqueMatchingTests' planner per draw, put a new planner here.
    protected SlotPlanner planner;

    protected SlotPlannerFixture()
    {
        var clump = SlotClump.New();
        (gameA, gameB, theme, holiday, current, other, replacement) = clump;
        games = clump.Games();
        activities = clump.Activities();
        planner = NewPlanner(Random.Shared);
        planner.SetSlots(clump.StartingSlots());
    }

    protected IReadOnlyList<SlotSelection> Slots => planner.Slots;

    protected List<ActivityEntity> Activities => activities;

    protected List<ActivityEntity> Candidates() => SlotTestData.Candidates(planner);

    protected SlotPlanner NewPlanner(Random random)
    {
        var p = new SlotPlanner(random);
        p.SetLibrary(games, activities);
        return p;
    }

    // Swaps in a planner that rolls with random, keeping the library, filters, slots and errors.
    protected void UseRandom(Random random) => planner = Reseeded(planner, random, games, activities);

    // Replace the library's contents; the planner keeps reading the same two lists.
    protected void SetGames(List<GameEntity> library) => Refill(games, library);

    protected void SetActivities(List<ActivityEntity> library) => Refill(activities, library);

    private void Refill<T>(List<T> list, List<T> library)
    {
        var copy = library.ToList();
        list.Clear();
        list.AddRange(copy);
        planner.SetLibrary(games, activities);
    }

    protected void Unique(bool on) => planner.Filter = planner.Filter with { UniqueGames = on };

    // Sets one id filter by the page field it is bound to there; the names keep the moved tests' data rows.
    protected void SetIds(string field, params Guid[] ids) => planner.Filter = field switch
    {
        "_custGameIds" => planner.Filter with { GameIds = ids },
        "_custThemeIds" => planner.Filter with { ThemeIds = ids },
        "_custHolidayIds" => planner.Filter with { HolidayIds = ids },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field)
    };

    protected void AddSlot(ActivityEntity activity) => SlotTestData.AddSlot(planner, activity);

    protected void SetSlots(params ActivityEntity[] slots) => SlotTestData.SetSlots(planner, slots);

    // Replaces the fixture library with one game per entry, holding that many activities each.
    protected List<GameEntity> UseLibrary(params int[] activitiesPerGame)
    {
        var (library, pool) = LibraryOf(activitiesPerGame);
        SetGames(library);
        SetActivities(pool);
        return library;
    }

    protected void AssertFilledSlots(int expected, bool distinctGames) => SlotTestData.AssertFilledSlots(planner, expected, distinctGames);
}
