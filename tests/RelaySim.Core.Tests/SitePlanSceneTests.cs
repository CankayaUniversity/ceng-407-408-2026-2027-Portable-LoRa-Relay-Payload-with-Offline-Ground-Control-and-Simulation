using RelaySim.Core.World;

namespace RelaySim.Core.Tests;

/// <summary>
/// The campus scene with buildings from the 2011 site plan (scenes/cankaya-campus-siteplan.json,
/// building CSV made by tools/siteplan/extract_buildings.py) against the OpenStreetMap scene.
/// </summary>
public class SitePlanSceneTests
{
    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static CampusScene Load(string file) => SceneLoader.Load(Path.Combine(Repo(), "scenes", file));

    [Fact]
    public void SitePlanScene_LoadsPlanAndOsmBuildings()
    {
        var osm = Load("cankaya-campus.json");
        var plan = Load("cankaya-campus-siteplan.json");

        // 9 outlines from the plan + 24 OSM buildings the plan does not draw.
        Assert.Equal(33, plan.Buildings.Count);
        Assert.Contains(plan.Buildings, b => b.Name == "Lojmanlar");
        Assert.Contains(plan.Buildings, b => b.Name == "Atıksu Arıtma Tesisi");
        // The academic core is not drawn in the plan, so it is still there from OSM.
        foreach (var name in new[] { "H Blok", "L Blok", "M Blok", "N Blok", "R Blok" })
            Assert.Contains(plan.Buildings, b => b.Name.StartsWith(name));
        // Every OSM building is present in the site plan scene under the same name.
        foreach (var b in osm.Buildings)
            Assert.Contains(plan.Buildings, p => p.Name == b.Name);
    }

    [Fact]
    public void SitePlanBuildings_StayWithin15mOfTheirOsmCounterpart()
    {
        var osm = Load("cankaya-campus.json").Buildings.ToDictionary(b => b.Name);
        var plan = Load("cankaya-campus-siteplan.json").Buildings;
        int moved = 0;
        foreach (var p in plan)
        {
            if (!osm.TryGetValue(p.Name, out var o)) continue; // plan-only buildings have no counterpart
            double d = System.Math.Sqrt(System.Math.Pow(p.Center.X - o.Center.X, 2) + System.Math.Pow(p.Center.Y - o.Center.Y, 2));
            Assert.True(d <= 15.0, $"{p.Name}: {d:F1} m from its OSM position");
            if (d > 0.5) moved++;
        }
        Assert.Equal(7, moved); // the 7 plan outlines that matched an OSM building
    }

    [Fact]
    public void SitePlanBuildings_StandOnTheTerrain()
    {
        var scene = Load("cankaya-campus-siteplan.json");
        foreach (var b in scene.Buildings)
        {
            Assert.True(b.HeightAboveGround > 0, $"{b.Name} has no height");
            foreach (var (x, y) in b.Corners())
                Assert.True(scene.Terrain.HeightAt(x, y) >= b.BaseZ - 1e-6, $"{b.Name} floats above the slope");
        }
    }
}
