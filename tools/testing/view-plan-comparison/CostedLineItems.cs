using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database.Rdbms;

internal static class CostedLineItems {
    internal const string Manual = "vAssocSeqLineItemsManual";
    internal const string Measured = "vAssocSeqLineItemsMeasured";

    internal static GeneratedDatabase Select(GeneratedDatabase generated, string output, bool allViews=false) {
        if(allViews && generated.SourceDatabaseName!="AdventureWorksDW2016"){
            File.WriteAllText(Path.Combine(output,"plan-selection.json"),JsonSerializer.Serialize(new {
                fixture=generated.SourceDatabaseName,affectedViews=Array.Empty<string>(),reason="no matching validated expression"
            }));
            return generated;
        }
        var bytes=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"join-training.json"));
        using var training=JsonDocument.Parse(bytes);
        var blocks=training.RootElement.EnumerateArray().ToArray();
        var alternatives=blocks.GroupBy(b=>b.GetProperty("Name").GetString()).Select(g=>new {
            Name=g.Key, Blocks=g.Count(),
            ManualMs=g.Average(b=>b.GetProperty("ManualMs").GetDouble()),
            MeasuredMs=g.Average(b=>b.GetProperty("MeasuredMs").GetDouble())
        }).ToArray();
        if(alternatives.Length!=2 || alternatives.Any(a=>a.Blocks!=2 || a.Name is not ("early" or "current")
            || !double.IsFinite(a.ManualMs) || !double.IsFinite(a.MeasuredMs) || a.MeasuredMs<=0))
            throw new InvalidDataException("Incomplete calibration for this fixture");
        var manual=alternatives.OrderBy(a=>a.ManualMs).ThenBy(a=>a.Name,StringComparer.Ordinal).First().Name;
        var measured=alternatives.OrderBy(a=>a.MeasuredMs).ThenBy(a=>a.Name,StringComparer.Ordinal).First().Name;
        if(!allViews && manual=="early")generated=LineItemsCandidate.Apply(generated,output,alias:Manual);
        if(measured=="early"){
            generated=allViews?LineItemsCandidate.Apply(generated,output):LineItemsCandidate.Apply(generated,output,alias:Measured);
        }
        File.WriteAllText(Path.Combine(output,"plan-selection.json"),JsonSerializer.Serialize(new {
            fixture=generated.SourceDatabaseName,view="dbo.vAssocSeqLineItems",
            profileSha256=Convert.ToHexString(SHA256.HashData(bytes)),alternatives,manual,measured,
            decisionStage="before FLinq compilation", calibrationBoundary="seven projected nullable integer joins and fiscal predicate"
        }));
        return generated;
    }
}
