using System.Net;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// <c>POST api/discord/check</c> (#304) through the route, over the saved settings and a fake Discord: eight named steps
/// in a fixed order, each OK, Failed or Not checked with a plain message, and each missing permission named.
/// </summary>
[TestClass]
public sealed class DiscordConnectionCheckTests
{
    private static readonly string[] StepNames =
    [
        "Token present", "Token accepted", "Server reachable", "Announcement channel reachable", "Poll channel reachable",
        "Server permissions", "Announcement channel permissions", "Poll channel permissions",
    ];

    private readonly DiscordHarness h = new();

    public TestContext TestContext { get; set; } = null!;

    private async Task<List<DiscordCheckStep>> Check() =>
        ApiResults.Value<List<DiscordCheckStep>>(await h.Api.Check(TestRequests.Empty(), TestContext.CancellationToken));

    private static string Outcomes(List<DiscordCheckStep> steps) => string.Join(", ", steps.Select(s => s.Outcome));

    private static DiscordCheckStep Step(List<DiscordCheckStep> steps, string name) => steps.Single(s => s.Name == name);

    [TestMethod]
    public async Task EverythingInPlace_EveryStepIsOk_InTheFixedOrder()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.AllGood();

        var steps = await Check();

        CollectionAssert.AreEqual(StepNames, steps.Select(s => s.Name).ToList());
        Assert.AreEqual(string.Join(", ", Enumerable.Repeat("Ok", 8)), Outcomes(steps));
        Assert.AreEqual("Signed in as EventBot.", Step(steps, "Token accepted").Message);
        Assert.AreEqual("Found the server Game Club.", Step(steps, "Server reachable").Message);
        Assert.AreEqual("Found #votes.", Step(steps, "Poll channel reachable").Message);
        Assert.AreEqual("The bot has View Channel, Send Messages, Send Polls, Embed Links, Read Message History.", Step(steps, "Poll channel permissions").Message);
        Assert.AreEqual("The bot has Manage Events.", Step(steps, "Server permissions").Message);
    }

    [TestMethod]
    public async Task NoToken_FailsTheFirstStep_AndChecksNothingElse_AndSendsNothing()
    {
        h.Seed();

        var steps = await Check();

        Assert.AreEqual("Failed, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked", Outcomes(steps));
        Assert.AreEqual("No bot token is stored. Paste it on this page and save it.", steps[0].Message);
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task ARejectedToken_FailsTokenAccepted_WithThe401Message_AndChecksNothingAfterIt()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.Answer("users/@me", HttpStatusCode.Unauthorized, "{\"message\":\"401: Unauthorized\",\"code\":0}");

        var steps = await Check();

        Assert.AreEqual("Ok, Failed, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked", Outcomes(steps));
        Assert.AreEqual("Discord rejected the bot token (401). Paste the current token from the Developer Portal.", steps[1].Message);
        Assert.AreEqual(1, h.Discord.Requests.Count);
    }

    [TestMethod]
    public async Task EachMissingChannelPermission_IsNamedOneByOne_InItsOwnChannel()
    {
        h.Seed();
        h.Tokens.Token = Token;
        // Announcements lack Embed Links only; the poll channel lacks Send Messages and Send Polls.
        h.Discord.AllGood()
            .Reset($"channels/{Announcement}/permissions/member/{Bot}")
            .Json($"channels/{Announcement}/permissions/member/{Bot}", new { permissions = (Bits.AllChannel & ~Bits.EmbedLinks).ToString() })
            .Reset($"channels/{Poll}/permissions/member/{Bot}")
            .Json($"channels/{Poll}/permissions/member/{Bot}", new { permissions = (Bits.ViewChannel | Bits.EmbedLinks | Bits.ReadMessageHistory).ToString() });

        var steps = await Check();

        Assert.AreEqual(("Failed", "The bot is missing: Embed Links."),
            (Step(steps, "Announcement channel permissions").Outcome.ToString(), Step(steps, "Announcement channel permissions").Message));
        Assert.AreEqual(("Failed", "The bot is missing: Send Messages, Send Polls."),
            (Step(steps, "Poll channel permissions").Outcome.ToString(), Step(steps, "Poll channel permissions").Message));
    }

    [TestMethod]
    [DataRow(Bits.ViewChannel, "Send Messages, Send Polls, Embed Links")]
    [DataRow(Bits.SendMessages, "View Channel, Send Polls, Embed Links")]
    [DataRow(Bits.SendPolls, "View Channel, Send Messages, Embed Links")]
    [DataRow(Bits.EmbedLinks, "View Channel, Send Messages, Send Polls")]
    [DataRow(0UL, "View Channel, Send Messages, Send Polls, Embed Links")]
    public void EachChannelBit_IsReadFromItsDocumentedValue(ulong granted, string missing)
    {
        Assert.AreEqual(missing, string.Join(", ", DiscordPermissionBits.Missing(granted, DiscordPermissionBits.Channel)));
    }

    [TestMethod]
    public void ManageEvents_IsBit33_AndAdministratorGrantsEverything()
    {
        CollectionAssert.AreEqual(new[] { "Manage Events" }, DiscordPermissionBits.Missing(Bits.AllChannel, DiscordPermissionBits.Guild));
        Assert.IsEmpty(DiscordPermissionBits.Missing(Bits.ManageEvents, DiscordPermissionBits.Guild));
        Assert.IsEmpty(DiscordPermissionBits.Missing(Bits.Administrator, DiscordPermissionBits.Guild));
        Assert.IsEmpty(DiscordPermissionBits.Missing(Bits.Administrator, DiscordPermissionBits.Channel));
    }

    [TestMethod]
    public async Task NoManageEventsOnTheServer_IsNamed()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.AllGood(guildBits: Bits.AllChannel);

        var step = Step(await Check(), "Server permissions");

        Assert.AreEqual((DiscordCheckOutcome.Failed, "The bot is missing: Manage Events."), (step.Outcome, step.Message));
    }

    [TestMethod]
    public async Task AChannelOfAnotherServer_IsNotReachable_AndItsPermissionsAreNotChecked()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.AllGood().Reset($"channels/{Poll}").Json($"channels/{Poll}", new { id = Poll, name = "elsewhere", guild_id = OtherGuild });

        var steps = await Check();

        Assert.AreEqual((DiscordCheckOutcome.Failed, "#elsewhere belongs to another server, not the saved one."),
            (Step(steps, "Poll channel reachable").Outcome, Step(steps, "Poll channel reachable").Message));
        Assert.AreEqual(DiscordCheckOutcome.NotChecked, Step(steps, "Poll channel permissions").Outcome);
        Assert.AreEqual(DiscordCheckOutcome.Ok, Step(steps, "Announcement channel permissions").Outcome);
    }

    [TestMethod]
    public async Task AnEmptyId_IsNotChecked_AndSaysWhichIdIsMissing()
    {
        h.Seed(announcement: "");
        h.Tokens.Token = Token;
        h.Discord.AllGood();

        var steps = await Check();

        Assert.AreEqual((DiscordCheckOutcome.NotChecked, "No announcement channel id is saved."),
            (Step(steps, "Announcement channel reachable").Outcome, Step(steps, "Announcement channel reachable").Message));
        Assert.AreEqual(DiscordCheckOutcome.NotChecked, Step(steps, "Announcement channel permissions").Outcome);
        Assert.AreEqual(0, h.Discord.Count($"channels/{Announcement}"));
    }

    [TestMethod]
    public async Task NoSettingsSaved_ChecksOnlyTheToken()
    {
        h.Tokens.Token = Token;
        h.Discord.AllGood();

        var steps = await Check();

        Assert.AreEqual("Ok, Ok, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked, NotChecked", Outcomes(steps));
        Assert.AreEqual("No server id is saved.", Step(steps, "Server reachable").Message);
    }

    [TestMethod]
    public async Task AChannelTheBotCannotSee_FailsReachableWithThe403Message()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.AllGood().Reset($"channels/{Announcement}")
            .Answer($"channels/{Announcement}", HttpStatusCode.Forbidden, "{\"message\":\"Missing Access\",\"code\":50001}");

        var step = Step(await Check(), "Announcement channel reachable");

        Assert.AreEqual((DiscordCheckOutcome.Failed, "The bot cannot see this channel (403). It needs View Channel there, and it must be in the server."),
            (step.Outcome, step.Message));
    }

    [TestMethod]
    public async Task APermissionsReadDiscordRefuses_IsCouldNotBeVerified_AndListsWhatToCheckByHand()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.AllGood().Reset($"guilds/{Guild}/permissions/member/{Bot}")
            .Answer($"guilds/{Guild}/permissions/member/{Bot}", HttpStatusCode.Forbidden, "{\"code\":50013}");

        var step = Step(await Check(), "Server permissions");

        Assert.AreEqual(DiscordCheckOutcome.NotChecked, step.Outcome);
        Assert.AreEqual("Could not be verified: The bot has no access to the server permissions (403). Invite it to the server and give it access. " +
            "Check by hand that the bot has: Manage Events.", step.Message);
    }

    [TestMethod]
    public async Task DiscordUnreachable_FailsTokenAccepted_WithAReadableMessage()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.Throws("users/@me");

        var steps = await Check();

        Assert.AreEqual((DiscordCheckOutcome.Failed, "Could not reach Discord. Try again shortly."), (steps[1].Outcome, steps[1].Message));
    }
}
