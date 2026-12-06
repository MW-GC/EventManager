using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Web.Services;

namespace MW_GC.EventManager.Web.Tests;

// What the slot tests (SlotPlannerFixture and SlotPageFixture, and the classes on them) share: the Activity and slot
// builders, a Random that always draws first, the planner's no-match messages, the library both fixtures start from
// (SlotClump) and the helpers both fixtures run on their planner. A fixture keeps only how it reaches that planner.
internal static class SlotTestData
{
    internal const string NoMatchMessage = "No activities match the current filters. Adjust the filters or add activities to the library.";
    internal const string AddSlotNoMatchReason = "No unused activity matches the current filters. Adjust the filters or add activities to the library.";

    // Stable sort keys and first-choice draws force the greedy dead end.
    internal sealed class FirstChoiceRandom : Random
    {
        public override int Next() => 0;
        public override int Next(int maxValue) => 0;
    }

    internal static ActivityEntity Activity(Guid game) => new() { Id = Guid.NewGuid(), GameId = game };

    internal static SlotSelection Slot(ActivityEntity activity) => new() { GameId = activity.GameId, ActivityId = activity.Id };

    // The library both fixtures start from: two Games, gameA holding current and replacement (replacement tagged with
    // the Theme theme and the Holiday holiday), gameB holding other. The slots start as current and other.
    internal sealed record SlotClump(Guid GameA, Guid GameB, Guid Theme, Guid Holiday, ActivityEntity Current, ActivityEntity Other, ActivityEntity Replacement)
    {
        internal static SlotClump New()
        {
            var (gameA, gameB, theme, holiday) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var replacement = Activity(gameA);
            replacement.ThemeIds = [theme];
            replacement.HolidayIds = [holiday];
            return new(gameA, gameB, theme, holiday, Activity(gameA), Activity(gameB), replacement);
        }

        internal List<GameEntity> Games() => [new() { Id = GameA }, new() { Id = GameB }];

        internal List<ActivityEntity> Activities() => [Current, Other, Replacement];

        internal List<SlotSelection> StartingSlots() => [Slot(Current), Slot(Other)];
    }

    // A library of one Game per entry, holding that many Activities each.
    internal static (List<GameEntity> Games, List<ActivityEntity> Activities) LibraryOf(params int[] activitiesPerGame)
    {
        var games = new List<GameEntity>();
        var activities = new List<ActivityEntity>();
        foreach (var count in activitiesPerGame)
        {
            var game = new GameEntity { Id = Guid.NewGuid() };
            games.Add(game);
            for (var i = 0; i < count; i++) activities.Add(Activity(game.Id));
        }
        return (games, activities);
    }

    // The planner that replaces this one to roll with random: the same library, filters, slots and errors.
    internal static SlotPlanner Reseeded(SlotPlanner planner, Random random, List<GameEntity>? games, List<ActivityEntity>? activities)
    {
        var reseeded = new SlotPlanner(random) { Filter = planner.Filter, GenerationError = planner.GenerationError, AddSlotError = planner.AddSlotError };
        reseeded.SetLibrary(games, activities);
        reseeded.SetSlots(planner.Slots);
        return reseeded;
    }

    // The re-roll candidates of the first slot.
    internal static List<ActivityEntity> Candidates(SlotPlanner planner) => planner.GetRerollCandidates(0);

    internal static void AddSlot(SlotPlanner planner, ActivityEntity activity) => planner.SetSlots([.. planner.Slots, Slot(activity)]);

    internal static void SetSlots(SlotPlanner planner, params ActivityEntity[] slots) => planner.SetSlots(slots.Select(Slot));

    internal static void AssertFilledSlots(SlotPlanner planner, int expected, bool distinctGames)
    {
        Assert.AreEqual(expected, planner.Slots.Count);
        Assert.IsNull(planner.GenerationError);
        Assert.AreEqual(expected, planner.Slots.Select(s => s.ActivityId).Distinct().Count());
        if (distinctGames) Assert.AreEqual(expected, planner.Slots.Select(s => s.GameId).Distinct().Count());
    }

    // A blocked Add Activity Slot keeps every slot, keeps the generation error and says why.
    internal static void AssertAddSlotRefused(SlotPlanner planner, string expectedReason)
    {
        const string error = "Previous generation failure";
        planner.GenerationError = error;
        var original = planner.Slots;
        var originalSlots = planner.Slots.ToArray();
        Assert.AreEqual(expectedReason, planner.GetAddSlotBlockedReason());

        planner.AddSlot();

        Assert.AreSame(original, planner.Slots);
        Assert.AreSequenceEqual(originalSlots, planner.Slots.ToArray());
        Assert.AreEqual(expectedReason, planner.AddSlotError);
        Assert.AreEqual(error, planner.GenerationError);
    }
}
