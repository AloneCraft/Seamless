using System;
using System.IO;
using System.Linq;
using Seamless.Database.Rdbms;

// Only substitute the two verified view definitions after resolving the fixture namespace.
internal static class LineItemsCandidate {
    internal const string Alternate = "vAssocSeqLineItemsPlanComparison";
    internal static DatabaseCatalog AddAlternate(DatabaseCatalog catalog, string alternate=Alternate) {
        return catalog with { Schemas=catalog.Schemas.Select(s=>{
            if(s.Name!="dbo") return s;
            var v=s.Views.Single(x=>x.Name=="vAssocSeqLineItems");
            if(s.Views.Any(x=>x.Name==alternate)) throw new InvalidOperationException("Duplicate diagnostic view");
            var copy=v with {Name=alternate,Definition=v.Definition!.Replace(v.Name,alternate,StringComparison.OrdinalIgnoreCase)};
            return new SchemaCatalog(s.Name,s.Tables,s.Views.Append(copy).ToArray(),s.Routines);
        }).ToArray() };
    }

    internal static GeneratedDatabase Apply(GeneratedDatabase catalog, string output, bool paired=false, string? alias=null, bool predicateOnly=false) {
        if (catalog.SourceDatabaseName is not ("AdventureWorksDW2016" or "AdventureWorksDW2017" or
            "AdventureWorksDW2019" or "AdventureWorksDW2022" or "AdventureWorksDW2025"))
            throw new InvalidOperationException("Unsupported fixture");
        string root = "q.Database.dbo.";
        var canonical = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory,"reference-views.cs"));
        var names = new[] { "vAssocSeqLineItems", "vDMPrep" };
        var files = catalog.Files.ToArray();
        foreach (var name in names) {
            string marker = "> " + name + "=>";
            var reference = canonical.Single(line => line.Contains(marker)).Trim()
                .Replace("global::AdventureWorksDW2016.", "global::"+catalog.SourceDatabaseName+".", StringComparison.Ordinal);
            var found = files.SelectMany(f=>f.Content.Split('\n')).Single(line=>line.Contains(marker)).Trim();
            if (found != reference) throw new InvalidOperationException("Unexpected definition of " + name);
        }
        var selected=alias??(paired?Alternate:"vAssocSeqLineItems");
        var markerForSelected="> "+selected+"=>";
        var slot = Array.FindIndex(files, f=>f.Content.Contains(markerForSelected, StringComparison.Ordinal));
        var source = files[slot];
        var old = source.Content.Split('\n').Single(line=>line.Contains(markerForSelected)).Trim();
        var header = old[..(old.IndexOf("=>",StringComparison.Ordinal)+2)];
        if (predicateOnly) {
            const string projection = "global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows(";
            const string predicateStart = "q.Database.dbo.vDMPrep.Where(x1=>";
            const string dateInput = ".JoinPairs(q.Database.dbo.DimDate,";
            var afterHeader = old[header.Length..];
            if (!afterHeader.StartsWith(projection+predicateStart,StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected outer filter");
            var split=afterHeader.IndexOf(", x1=>new ",StringComparison.Ordinal);
            if (split<0||afterHeader[split-1]!=')')
                throw new InvalidOperationException("Unexpected outer projection");
            var filter=ReplaceOnce(afterHeader[(projection.Length+predicateStart.Length)..(split-1)],
                "x1.FiscalYear","d.FiscalYear");
            var prep=files.SelectMany(f=>f.Content.Split('\n')).Single(line=>line.Contains("> vDMPrep=>")).Trim();
            var expanded=prep[(prep.IndexOf("=>",StringComparison.Ordinal)+2)..^1];
            var filtered=ReplaceOnce(expanded,dateInput,".JoinPairs(q.Database.dbo.DimDate.Where(d=>"+filter+"),");
            var expression=header+projection+filtered+afterHeader[split..];
            files[slot]=source with {Content=ReplaceOnce(source.Content,old,expression)};
            File.WriteAllText(Path.Combine(output,selected+".cs"),expression);
            return catalog with {Files=files};
        }
        var chain = root + "FactInternetSales";
        // The projected tuple of each JoinPairs is (previous tuple, matched dimension).
        string Field(int depth, int input, string field, string parameter) =>
            parameter + string.Concat(Enumerable.Repeat(".Item1",depth-input)) + (input==0?"":".Item2") + "." + field;
        var steps = new (string table, int from, string left, string right)[] {
            ("DimDate",0,"OrderDateKey","DateKey"),
            ("DimCustomer",0,"CustomerKey","CustomerKey"),
            ("DimGeography",2,"GeographyKey","GeographyKey"),
            ("DimProduct",0,"ProductKey","ProductKey"),
            ("DimProductSubcategory",4,"ProductSubcategoryKey","ProductSubcategoryKey"),
            ("DimSalesTerritory",3,"SalesTerritoryKey","SalesTerritoryKey"),
            ("DimProductCategory",5,"ProductCategoryKey","ProductCategoryKey")
        };
        for (int i=0;i<steps.Length;i++) {
            var s=steps[i];
            var right=root+s.table;
            if (i==0) right+=".Where(d=>d.FiscalYear==(short)2013)";
            chain+=$".JoinPairs({right},l=>(int?)({Field(i,s.from,s.left,"l")}),r=>(int?)(r.{s.right}))";
        }
        var order=Field(7,0,"SalesOrderNumber","x");
        var lineNumber=Field(7,0,"SalesOrderLineNumber","x");
        var model=Field(7,4,"ModelName","x");
        var product=Field(7,4,"EnglishProductName","x");
        var expr=$"global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows({chain},x=>new global::{catalog.SourceDatabaseName}.Views.dbo.{selected}({order},(byte?)({lineNumber}),({model}??{product})));";
        files[slot]=source with { Content=source.Content.Replace(old,header+expr,StringComparison.Ordinal) };
        File.WriteAllText(Path.Combine(output,alias is null?"direct-expression.cs":alias+".cs"),header+expr);
        return catalog with { Files=files };
    }
    private static string ReplaceOnce(string text,string old,string replacement) {
        var index=text.IndexOf(old,StringComparison.Ordinal);
        if(index<0||text.IndexOf(old,index+old.Length,StringComparison.Ordinal)>=0)
            throw new InvalidOperationException("Expected one occurrence of "+old);
        return text[..index]+replacement+text[(index+old.Length)..];
    }
}
