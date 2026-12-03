using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;

internal sealed class ViewSitePlans {
    readonly Dictionary<string,JsonElement> rows;
    internal readonly Dictionary<string,string> Aliases=new();
    internal ViewSitePlans(string db){
        using var file=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"point-sites.json")));
        rows=file.RootElement.EnumerateObject().Select(p=>p.Value).Where(v=>v.GetProperty("database").GetString()==db
            &&v.GetProperty("sites").GetArrayLength()>0).ToDictionary(v=>v.GetProperty("view").GetString()!,v=>v.Clone());
    }
    internal DatabaseCatalog Add(DatabaseCatalog catalog){
        return catalog with{Schemas=catalog.Schemas.Select(s=>{
            var copies=s.Views.ToList();
            foreach(var v in s.Views){
                if(!rows.TryGetValue(s.Name+"."+v.Name,out var row))continue;
                var alias=row.GetProperty("alias").GetString()!;
                if(copies.Any(c=>c.Name==alias))throw new InvalidDataException("Alias collision");
                // The FROM clause can refer to a base table with the same unqualified name.
                var schema=Regex.Escape(s.Name);
                var name=Regex.Escape(v.Name);
                var header=new Regex(@"\b(?:CREATE(?:\s+OR\s+ALTER)?|ALTER)\s+VIEW\s+(?:(?:\["+schema+@"\]|"+schema+@")\s*\.\s*)?(?<name>\["+name+@"\]|"+name+@")(?=\s|\()",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
                var declaration=header.Match(v.Definition!);
                if(!declaration.Success)throw new InvalidDataException("View declaration not identified: "+s.Name+"."+v.Name);
                var token=declaration.Groups["name"];
                var definition=v.Definition!.Remove(token.Index,token.Length).Insert(token.Index,"["+alias+"]");
                copies.Add(v with{Name=alias,Definition=definition});
            }
            return new SchemaCatalog(s.Name,s.Tables,copies.ToArray(),s.Routines);
        }).ToArray()};
    }
    internal GeneratedDatabase Apply(GeneratedDatabase generated,string output){
        var files=generated.Files.ToList();
        var log=new List<string>();
        foreach(var (full,row) in rows){
            var orig=generated.Views.Single(v=>v.SourceSchema+"."+v.SourceName==full);
            var alias=row.GetProperty("alias").GetString()!;
            var slot=files.FindIndex(f=>f.Content.Contains("> "+alias+"=>",StringComparison.Ordinal));
            if(slot<0){log.Add(full+" unsupported: no translated alias");continue;}
            var file=files[slot];var source=file.Content;
            var old=source.Split('\n').Single(l=>l.Contains("> "+alias+"=>")).Trim();
            if(old.Replace(alias,orig.PropertyName)!=row.GetProperty("expected").GetString()){
                log.Add(full+" unsupported: translation differs from captured definition");continue;
            }
            var expr=row.TryGetProperty("verifiedGraph",out var graph)?graph.GetString()!.Replace("vDMPrepPlanComparison",alias,StringComparison.Ordinal):old;
            int i=0;
            foreach(var site in row.GetProperty("sites").EnumerateArray()){
                string S(string name)=>site.GetProperty(name).GetString()!;
                string syntax=S("syntax"),schema=S("schemaMember"),table=S("tableMember");
                if(expr.IndexOf(syntax,StringComparison.Ordinal)<0||expr.IndexOf(syntax,StringComparison.Ordinal)!=expr.LastIndexOf(syntax,StringComparison.Ordinal))
                    throw new InvalidDataException("Unverified join binding in "+full);
                var point=site.GetProperty("sqlPointCandidate").GetBoolean();
                var method=S("method")=="LeftJoinPairs"?"LeftPointOrHash":"PointOrHash";
                var args=",static id=>new global::"+generated.TypeNamespace+".Keys."+schema+"."+table+
                        "(id),"+Lit(full+"#"+i)+","+Lit(S("table"))+","+Lit(row.GetProperty("leading").GetString()??"")+
                        (point?",true,2d,1d":",false,1d,2d")+")";
                expr=expr.Replace(syntax,"."+method+"(q.Database."+schema+"."+table+","+S("probe")+","+S("build")+args,StringComparison.Ordinal);
                i++;
            }
            files[slot]=file with{Content=source.Replace(old,expr,StringComparison.Ordinal)};
            Aliases.Add(orig.SchemaPropertyName.TrimStart('@')+"."+orig.PropertyName.TrimStart('@'),orig.SchemaPropertyName.TrimStart('@')+"."+alias);
            log.Add(full+" sites="+i);
            File.WriteAllText(Path.Combine(output,alias+".cs"),expr);
        }
        for(int i=0;i<files.Count;i++){
            if(files[i].Content.Contains(".PointOrHash(")||files[i].Content.Contains(".LeftPointOrHash("))
                files[i]=files[i] with{Content="using global::ViewPointExperiment;\n"+files[i].Content};
        }
        if(Aliases.Count>0)
            files.Add(new GeneratedSourceFile("ViewPointExperiment.cs",File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"PointChoice.template"))));
        File.WriteAllLines(Path.Combine(output,"site-coverage.txt"),log);
        return generated with{Files=files.ToArray()};
    }
    static string Lit(string value)=>JsonSerializer.Serialize(value);
}
