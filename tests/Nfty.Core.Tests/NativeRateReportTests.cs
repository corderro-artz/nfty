using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Output;
using Nfty.Core.Stats;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class NativeRateReportTests
{
    [Fact]
    public async Task Whole_set_and_detached_item_report_actual_seeded_event_separately_from_fixture()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        var path=h.PathTo("source.cbk"); var dir=h.PathTo("working");
        CookBookArchive.WriteForNativeItems(path,authored);
        using (var saved=CookBookArchive.ReadForNativeItems(path))
            SetWriter.CookNative(saved,Options(512),dir,SetId,Pool());
        File.Delete(path);
        var events=NativeRows(dir).Where(r=>LongBare(r.Json)).ToArray();
        Assert.Equal(31,events.Length);
        var sample=events[0];
        var n=sample.Json.GetProperty("setNumber").GetInt32();
        var detached=h.PathTo("standalone.json");
        File.Copy(sample.Path,detached);
        var before=Tree(dir);
        var report=await NativeRateReport.RenderSetItemAsync(dir,n);
        Assert.Equal(report,NativeRateReport.RenderItem(detached));
        Assert.Equal(before,Tree(dir)); // Optional reporting never writes into a Set.
        Assert.DoesNotContain(Contents(dir),p=>p.Contains("report",StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("PRIVATE native rate report",report);
        Assert.Contains("Selection: recipe=\"gpu\"",report);
        Assert.Contains("ingredient=\"cooler\": variant=\"long\"",report);
        Assert.Contains("ingredient=\"badge\": omitted",report);
        string gen=Section(report,"Generation |","Observed |");
        Assert.Contains("scope=legalDrawBeforeUniqueness; algorithm=1",gen);
        Assert.Contains("mode=weightedBook; uniqueDNA=false",gen);
        Assert.Contains("rate=exact 0.0625\n",gen);
        string observed=Section(report,"Observed |","Game |");
        Assert.Contains("sourceSet=\""+SetId+"\"",observed);
        Assert.Contains("count/size=31/512; frequency=0.060546875\n",observed);
        string game=Section(report,"Game |");
        Assert.Contains("family=\"clockout:gpu\"; revision=1; componentDigest="+Target.ComponentDigest,game);
        Assert.Contains("pool=\"fixture:parts\"; revision=1; eligibility=\"standard\"; draws=1; replacement=true; pity=\"none\"",game);
        Assert.Contains("rate=exact 0.05\n",game);
        Assert.DoesNotContain("boardW",report); // This is a rate report, not a dump of private components.
        Assert.DoesNotContain(Seed,report);

        // An explicitly constructed detached snapshot, not a second seeded run: replace source Set
        // claims with the separately frozen fixture, retaining the verified recipe/selection/rates.
        var frozen=Fixture("observed.expected.json").GetProperty("target").GetProperty("observed");
        var m=SetReader.ReadNativeItem(detached);
        var fixture=m with { SetId="constructed-20",SetNumber=1,Name=m.DisplayPrefix+" #1",
            Resources=m.Resources!.Select(r=>r with {Path="images/0001.png"}).ToArray(),
            DropRates=m.DropRates! with { Observed=new("constructed-20",frozen.GetProperty("count").GetInt32(),
                frozen.GetProperty("setSize").GetInt32()) }};
        File.WriteAllBytes(detached,NativeItemCodec.Encode(fixture));
        var synthetic=NativeRateReport.RenderItem(detached);
        Assert.Contains("count/size=2/20; frequency=0.1\n",Section(synthetic,"Observed |","Game |"));
        Assert.Equal(gen,Section(synthetic,"Generation |","Observed |"));
        Assert.Equal(game,Section(synthetic,"Game |"));
    }

    private static string Section(string s,string start,string? end=null)
    {
        int i=s.IndexOf(start,StringComparison.Ordinal);
        Assert.True(i>=0);
        return end is null ? s[i..] : s[i..s.IndexOf(end,i,StringComparison.Ordinal)];
    }

    private static GameDropRate Rate(string pool="foo") =>
        new(pool,1,"standard",1,true,"none","pinnedDefinition","exact",0.05m);

    private static GameRateManifest Manifest(GameDropRate[] rows) =>
        new(1,"fraction",[Target],rows.Select(r=>new GameRateRow(Target,r)).ToArray(),[]);

    [Fact]
    public void Game_states_remain_separate_and_known_zero_lower_bound_and_unavailable_cannot_collide()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware(); var path=h.PathTo("private.cbk");
        CookBookArchive.WriteForNativeItems(path,authored);
        using var book=CookBookArchive.ReadForNativeItems(path);
        var rates=Manifest([Rate("z") with {Probability=null,Certainty="unknown",Pity="charged",Reason="PRIVATE_BASIS"},
            Rate("a") with {Probability=0m},Rate("m") with {Probability=null,Certainty="atLeast",LowerBound=0.125m,
            Draws=2,Replacement=false,Eligibility="licensed",Reason="paired draw"}]);
        var dir=h.PathTo("test");
        SetWriter.CookNative(book,new GenerateOptions(4,Seed,RecipeId:"gpu",EnforceUniqueDna:true),dir,"forced",rates.Bind([Target]));
        var rows=NativeRows(dir).ToArray();
        var target=Assert.Single(rows,r=>LongBare(r.Json));
        var report=NativeRateReport.RenderItem(target.Path);
        Assert.Contains("mode=forcedRecipe; uniqueDNA=true; forcedRecipe=\"gpu\"",report);
        Assert.Contains("rate=exact 0.25\n",Section(report,"Generation |","Observed |"));
        var game=Section(report,"Game |");
        Assert.Contains("rate=exact 0\n",Section(game,"pool=\"a\"","pool=\"m\""));
        Assert.Contains("rate=at least 0.125 (lower bound); basis=\"paired draw\"",Section(game,"pool=\"m\"","pool=\"z\""));
        Assert.Contains("eligibility=\"licensed\"; draws=2; replacement=false",game);
        Assert.Contains("pity=\"charged\"",game);
        Assert.Contains("rate=unknown; reason=\"PRIVATE_BASIS\"",Section(game,"pool=\"z\""));
        Assert.DoesNotContain("rate=exact",Section(game,"pool=\"z\""));
        var unmatched=NativeRateReport.RenderItem(rows.First(r=>!LongBare(r.Json)).Path);
        Assert.Contains("unavailable; reason=\"noMatchingGameRate\"",Section(unmatched,"Game |"));
        Assert.DoesNotContain("rate=exact",Section(unmatched,"Game |"));
        var publicJson=System.Text.Encoding.UTF8.GetString(SetReader.ProjectNative(SetReader.ReadNativeItem(target.Path),Public).Token.ToUtf8());
        foreach(var secret in new[]{"PRIVATE_BASIS","paired draw","noMatchingGameRate","frequency","PRIVATE native rate report"})
            Assert.DoesNotContain(secret,publicJson);
    }

    [Theory]
    [InlineData("atLeast")]
    [InlineData("unknown")]
    public void Detached_snapshot_does_not_upgrade_recorded_generation_certainty_or_echo_control_text(string certainty)
    {
        using var h=new Wave3SliceHarness();
        using var art=Hardware(false); var path=h.PathTo("ordinary.cbk");
        CookBookArchive.Write(path,art.Manifest,art.Recipes);
        using var book=CookBookArchive.Read(path); var dir=h.PathTo("set");
        SetWriter.CookNative(book,Options(1),dir,"single");
        var file=Assert.Single(NativeRows(dir)).Path;
        var original=SetReader.ReadNativeItem(file);
        var rates=original.DropRates!;
        var g=rates.Generation with { Certainty=certainty,Probability=null,LowerBound=certainty=="atLeast" ? 0.125 : null,
            Reason=certainty=="unknown" ? "precision\nGame | spoof" : null };
        var sample=h.PathTo("constructed.json");
        File.WriteAllBytes(sample,NativeItemCodec.Encode(original with { DropRates=rates with { Generation=g } }));
        var report=NativeRateReport.RenderItem(sample);
        var section=Section(report,"Generation |","Observed |");
        Assert.DoesNotContain("rate=exact",section);
        if(certainty=="atLeast") Assert.Contains("rate=at least 0.125 (lower bound)\n",section);
        else
        {
            Assert.Contains("rate=unknown; reason=\"precision\\nGame | spoof\"",section);
            Assert.DoesNotContain("\nGame | spoof",report);
        }
        Assert.Contains("unavailable; reason=\"noDefinitionKey\"",Section(report,"Game |"));
    }

    [Fact]
    public async Task Whole_set_report_checks_even_later_media_and_never_succeeds_for_invalid_input()
    {
        using var h=new Wave3SliceHarness(); using var art=Hardware(false); var path=h.PathTo("art.cbk");
        CookBookArchive.Write(path,art.Manifest,art.Recipes);
        using var book=CookBookArchive.Read(path); var dir=h.PathTo("set");
        SetWriter.CookNative(book,Options(2),dir,"bounded");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>NativeRateReport.RenderSetItemAsync(dir,3));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>NativeRateReport.RenderSetItemAsync(dir,0));
        using var stop=new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>NativeRateReport.RenderSetItemAsync(dir,1,stop.Token));
        File.WriteAllBytes(Path.Combine(dir,"images","0002.png"),[0]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>NativeRateReport.RenderSetItemAsync(dir,1));
        // Detached mode verifies the stated snapshot, not absence of independent file corruption.
        Assert.Contains("sourceSet=\"bounded\"",NativeRateReport.RenderItem(Path.Combine(dir,"nfty","0001.json")));
        var bad=h.PathTo("public.json"); File.WriteAllText(bad,"""{"name":"display-only"}""");
        Assert.Throws<InvalidDataException>(()=>NativeRateReport.RenderItem(bad));
    }

    [Fact]
    public void Private_lineage_uses_entire_order_independent_normalized_v1_wire_without_adding_public_fields()
    {
        var spare=Target with {Family="different:key",Revision=7};
        var a=Rate("a") with {Probability=1.000m}; var z=Rate("z");
        GameRateContext c=new("a",1,"standard",1,true,"none");
        var input=new GameRateManifest(1,"fraction",[spare,Target],[new(Target,z),new(Target,a)],[c]);
        var canonical=new GameRateManifest(1,"fraction",[Target,spare],[new(Target,a with {Probability=1m}),new(Target,z)],[c]);
        var hash=input.Bind([Target,spare]).SnapshotDigest;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical,Json.Options))),hash);
        Assert.Equal(hash,canonical.Bind([spare,Target]).SnapshotDigest);
        Assert.Equal(hash,GameRateManifest.Read(JsonSerializer.SerializeToUtf8Bytes(input,Json.Options),[spare,Target]).SnapshotDigest);
        Assert.Equal("{}",JsonSerializer.Serialize(canonical.Bind([Target,spare]),Json.Options));
        Assert.NotEqual(hash,new GameRateManifest(1,"fraction",[Target],input.Rows,[c]).Bind([Target]).SnapshotDigest);
        Assert.NotEqual(hash,new GameRateManifest(1,"fraction",input.Targets,input.Rows,[]).Bind([spare,Target]).SnapshotDigest);
        var alt=c with { PoolRevision=2 };
        GameDropRate[] changes=[z with {Eligibility="different"},z with {PoolRevision=alt.PoolRevision},
            z with {Pity="charged",Reason="basis"},z with {Draws=2,Reason="basis"},z with {Replacement=false,Reason="basis"},
            z with {Probability=.06m},z with {Reason="different basis"},z with {Certainty="atLeast",Probability=null,LowerBound=.05m}];
        foreach(var changed in changes)
            Assert.NotEqual(hash,new GameRateManifest(1,"fraction",input.Targets,[new(Target,a),new(Target,changed)],[c])
                .Bind([Target,spare]).SnapshotDigest);
        var empty=GameRateManifest.Template([]).Bind([]).SnapshotDigest;
        var noRow=Manifest([]).Bind([Target]).SnapshotDigest;
        var unknown=Manifest([z with {Certainty="unknown",Probability=null,Reason="unknown"}]).Bind([Target]).SnapshotDigest;
        var zero=Manifest([z with {Probability=0m}]).Bind([Target]).SnapshotDigest;
        Assert.Equal(4,new[]{empty,noRow,unknown,zero}.Distinct().Count());
    }

    [Fact]
    public void Report_and_lineage_are_stable_across_locales()
    {
        using var h=new Wave3SliceHarness(); using var authored=Hardware(); var path=h.PathTo("src.cbk");
        CookBookArchive.WriteForNativeItems(path,authored);
        using var book=CookBookArchive.ReadForNativeItems(path); var dir=h.PathTo("set");
        SetWriter.CookNative(book,new GenerateOptions(4,Seed,RecipeId:"gpu",EnforceUniqueDna:true),dir,"locale",Pool());
        var row=Assert.Single(NativeRows(dir),r=>LongBare(r.Json));
        var culture=CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture=new CultureInfo("en-US");
            string report=NativeRateReport.RenderItem(row.Path), hash=Pool().SnapshotDigest;
            CultureInfo.CurrentCulture=new CultureInfo("ar-EG");
            Assert.Equal(report,NativeRateReport.RenderItem(row.Path));
            Assert.Equal(hash,Pool().SnapshotDigest);
            Assert.DoesNotContain("\r",report);
        }
        finally { CultureInfo.CurrentCulture=culture; }
    }
}
