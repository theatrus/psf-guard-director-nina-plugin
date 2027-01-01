using System.Collections.Immutable;
using System.Text.Json.Nodes;
using PsfGuard.Director.Plugin.Acquisition;
using PsfGuard.Director.Runtime;
using Xunit;

namespace PsfGuard.Director.Tests;

public sealed partial class GeometryTests
{
    private const ulong Hour = 3_600_000;
    // The evening of 29 September 2026 at the test site: the Moon, three days
    // past full, rises a while after dusk.
    private const ulong Dusk = 1_790_737_200_000;

    private static (DirectorProgram, DirectorConstraints, PlannerState) MoonriseNight()
    {
        var program = Program();
        var goal = program.Assignment.Goals[0] with { EligibleWindows = [new(Dusk, Dusk + 9 * Hour)] };
        program = program with
        {
            Assignment = program.Assignment with
            {
                ValidFromMs = Dusk,
                ExpiresAtMs = Dusk + 9 * Hour,
                Goals = [goal with { Id = "ha" }, goal with { Id = "oiii" }]
            },
            Configuration = program.Configuration with { Filters = [new("Ha", 1), new("OIII", 2)] },
            // High all night, and far from the Moon.
            Targets = [program.Targets[0] with { IcrsRaMas = 1_188_000_000, IcrsDecMas = 270_000_000 }],
            Recipes = [
                program.Recipes[0] with { Id = "ha", FilterId = "Ha", Moonlight = new(new(0.4, 0.9)) },
                program.Recipes[0] with { Id = "oiii", FilterId = "OIII", Moonlight = new(new(1.2, 0.9), 1.5) }],
            Bindings = [new("ha", "target", "ha"), new("oiii", "target", "oiii")]
        };
        var constraints = Constraints();
        constraints = constraints with
        {
            Rig = constraints.Rig with { Orientation = new(0, 0, 0, Dusk - Hour, Dusk + 10 * Hour) },
            Goals = [constraints.Goals[0] with { GoalId = "ha" }, constraints.Goals[0] with { GoalId = "oiii" }]
        };
        return (program, constraints, State() with { NowMs = Dusk, ConditionsValidUntilMs = Dusk + 9 * Hour });
    }

    [Fact]
    public async Task OiiiIsTakenWhileTheMoonIsDownAndHaWhileItIsUp()
    {
        var directory = Directory.CreateTempSubdirectory("director-moonlight-");
        var (program, constraints, dusk) = MoonriseNight();
        try
        {
            await using var runtime = new RuntimeController(ProcessTests.BundleDirectory, directory.FullName);
            await runtime.StartAsync("rig-test");
            Assert.Null((await runtime.OpenGeometryAsync(program, constraints, dusk)).Error);
            Assert.Equal("oiii", (await runtime.EvaluateGeometryAsync(constraints, dusk)).Value!.GoalId);
            var costs = (await runtime.ReadMoonlightCostsAsync(dusk)).Value!.Costs;
            Assert.Equal(2, costs.Length);
            Assert.All(costs, cost => Assert.Equal(1, cost.Penalty));
            Assert.Null(DirectorSessionText.Moonlight(costs, "oiii", goal => goal));

            var moonlit = dusk with { NowMs = Dusk + 8 * Hour };
            Assert.Equal("ha", (await runtime.EvaluateGeometryAsync(constraints, moonlit)).Value!.GoalId);
            costs = (await runtime.ReadMoonlightCostsAsync(moonlit)).Value!.Costs;
            Assert.Equal(["oiii", "ha"], costs.Select(cost => cost.GoalId));
            Assert.Equal(1.5, costs[0].Limit);
            Assert.Null(costs[1].Limit);
            Assert.True(costs[0].Penalty > 1.5 && costs[1].Penalty > 1);
            Assert.Matches(@"^Moonlight costs .*× for oiii now, over its limit of 1\.5×\. Taking ha at .*×\.$",
                DirectorSessionText.Moonlight(costs, "ha", goal => goal));
            // Work already prepared is checked against the limit again.
            Assert.Equal(LedgerError.PreparationNotSelected, (await runtime.BeginGeometryPreparationAsync("prep", "oiii",
                new(program.Configuration, null, false, false, 0), Estimates(), constraints, moonlit)).Error);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("ha", "Moonlight costs 5.1× for OIII now, over its limit of 3.0×. Taking Ha at 2.8×.")]
    [InlineData("l", "Moonlight costs 5.1× for OIII now, over its limit of 3.0×. Taking L.")]
    [InlineData(null, "Moonlight costs 5.1× for OIII now, over its limit of 3.0×.")]
    [InlineData("oiii", null)]
    public void TheCostOfMoonlightExplainsTheChoice(string? taken, string? expected) =>
        Assert.Equal(expected, DirectorSessionText.Moonlight([new("oiii", 5.13, 3), new("ha", 2.79, null)], taken,
            goal => goal switch { "oiii" => "OIII", "ha" => "Ha", _ => "L" }));

    [Fact]
    public void AMoonlightLimitCanMakeAnExposureWait()
    {
        var recipe = Program().Recipes[0];
        Assert.False(recipe.WaitsForMoon);
        Assert.False((recipe with { Moonlight = new(new(0.4, 0.9)) }).WaitsForMoon);
        Assert.True((recipe with { Moonlight = new(new(0.4, 0.9), 3) }).WaitsForMoon);
        Assert.DoesNotContain("moonlight", ProgramContract.Encode(recipe).ToJsonString());
        Assert.Equal("""{"response":{"moonlight":0.4,"sky":0.9},"limit":3}""",
            ProgramContract.Encode(recipe with { Moonlight = new(new(0.4, 0.9), 3) })["moonlight"]!.ToJsonString());
    }

    [Theory]
    [InlineData("other", "2", "null")]
    [InlineData("goal", "0.5", "null")]
    [InlineData("goal", "2", "0.5")]
    [InlineData("goal", "2", "\"none\"")]
    public async Task MalformedMoonlightCostsFaultTheSession(string goal, string penalty, string limit)
    {
        await using var peer = await TestPeer.CreateAsync("none", ledger: operation =>
            operation.GetProperty("action").GetString() == "open_geometry" ? Opened()
            : JsonNode.Parse($$"""{"status":"moonlight_costed","costs":[{"goal_id":"{{goal}}","penalty":{{penalty}},"limit":{{limit}}}]}""")!.AsObject());
        await peer.Session.OpenGeometryAsync(Program(), Constraints(), State(), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Session.ReadMoonlightCostsAsync(State(), default));
        Assert.False(peer.Session.IsReady);
    }
}
