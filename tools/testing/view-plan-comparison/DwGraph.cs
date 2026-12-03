using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Seamless.Database.Rdbms;

internal static class DwGraph {
    internal const string Alternate="vDMPrepPlanComparison";

    internal static DatabaseCatalog AddAlternate(DatabaseCatalog catalog) => catalog with {
        Schemas=catalog.Schemas.Select(s=>{
            if(s.Name!="dbo")return s;
            if(s.Views.Any(v=>v.Name==Alternate))throw new InvalidDataException("View already exists");
            var original=s.Views.Single(v=>v.Name=="vDMPrep");
            var copy=original with {Name=Alternate, Definition=original.Definition!.Replace(original.Name,Alternate,StringComparison.OrdinalIgnoreCase)};
            return new SchemaCatalog(s.Name,s.Tables,s.Views.Append(copy).ToArray(),s.Routines);
        }).ToArray()
    };

    internal static GeneratedDatabase Apply(GeneratedDatabase generated,string output) {
        using var document=JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"dw-graphs.json")));
        var graph=document.RootElement.EnumerateArray().Single(row=>row.GetProperty("database").GetString()==generated.SourceDatabaseName);
        var expected=graph.GetProperty("expected").GetString()!;
        var files=generated.Files.ToArray();
        var slot=Array.FindIndex(files,f=>f.Content.Contains("> "+Alternate+"=>",StringComparison.Ordinal));
        if(slot<0)throw new InvalidDataException("Missing alternate");
        var file=files[slot];
        var lines=file.Content.Split('\n');
        var original=lines.Single(l=>l.Contains("> vDMPrep=>",StringComparison.Ordinal)).Trim();
        var alias=lines.Single(l=>l.Contains("> "+Alternate+"=>",StringComparison.Ordinal)).Trim();
        if(original!=expected || alias.Replace(Alternate,"vDMPrep",StringComparison.Ordinal)!=expected)
            throw new InvalidDataException("The view or its clone differs from the verified translation");
        files[slot]=file with { Content=file.Content.Replace(alias,graph.GetProperty("replacement").GetString()!,StringComparison.Ordinal) };
        File.WriteAllText(Path.Combine(output,"dw-graph.json"),graph.GetRawText());
        return generated with {Files=files};
    }
}
