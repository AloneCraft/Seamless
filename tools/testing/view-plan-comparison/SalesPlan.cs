using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Seamless.Database.Rdbms;

internal static class SalesPlan {
    internal const string Existing="vSalesPersonExistingPlan";
    internal const string Indexed="vSalesPersonWithPrefix";

    internal static DatabaseCatalog Add(DatabaseCatalog catalog){
        return catalog with {Schemas=catalog.Schemas.Select(s=>{
            if(s.Name!="Sales")return s;
            var original=s.Views.Single(v=>v.Name=="vSalesPerson");
            if(s.Views.Any(v=>v.Name==Existing || v.Name==Indexed))throw new InvalidOperationException("Name collision");
            var clones=new[]{Existing,Indexed}.Select(name=>original with {Name=name,Definition=original.Definition!.Replace(original.Name,name,StringComparison.OrdinalIgnoreCase)});
            return new SchemaCatalog(s.Name,s.Tables,s.Views.Concat(clones).ToArray(),s.Routines);
        }).ToArray()};
    }
    internal static GeneratedDatabase Apply(GeneratedDatabase generated,string directory){
        if(generated.SourceDatabaseName!="AdventureWorks2017")throw new NotSupportedException("Unsupported catalog");
        using var graph=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"sales-graph.json")));
        var files=generated.Files.ToList();
        var slot=files.FindIndex(f=>f.Content.Contains("> vSalesPerson=>"));
        var file=files[slot];
        var expected=graph.RootElement.GetProperty("expected").GetString()!;
        var source=file.Content;
        if(source.Split('\n').Single(l=>l.Contains("> vSalesPerson=>")).Trim()!=expected)throw new InvalidDataException("Unverified source");
        foreach(var alias in new[]{Existing,Indexed}){
            var before=source.Split('\n').Single(l=>l.Contains("> "+alias+"=>")).Trim();
            if(before.Replace(alias,"vSalesPerson")!=expected)throw new InvalidDataException("Clone differs");
            var after=graph.RootElement.GetProperty("variants").GetProperty(alias).GetString()!;
            source=source.Replace(before,after,StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(directory,alias+".cs"),after);
        }
        files[slot]=file with {Content="using global::SalesPrefixExperiment;\n"+source};
        files.Add(new GeneratedSourceFile("SalesPrefixExperiment.cs",File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"PrefixIndex.template"))));
        return generated with {Files=files.ToArray()};
    }
}
