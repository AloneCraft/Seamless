using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

// Training-only projected input. Ordinal is part of row identity, so duplicate probe keys survive.
internal static class JoinCalibration {
    internal readonly record struct TrainingRow(int Ordinal,int? Key);
    internal sealed class Input(int?[] keys):Seamless.Collections.ISet<TrainingRow> {
        public int Count=>keys.Length;
        public bool Contains(TrainingRow item)=>item.Ordinal>=0&&item.Ordinal<Count&&keys[item.Ordinal]==item.Key;
        public IEnumerator<TrainingRow> GetEnumerator(){
            for(int i=0;i<Count;i++)yield return new(i,keys[i]);
        }
        IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
    }

    internal sealed record Stage(string Table,int BuildRows,int Probes,int Matches,double[] SamplesMs);
    internal sealed record Profile(string Name,int FactRows,int DateRows,Stage[] Stages,double FilterMs) {
        public double MeasuredMs=>Stages.Sum(s=>Median(s.SamplesMs))+FilterMs;
        // Manual unit costs in ns: insert 50, probe 30, evaluate fiscal predicate 12.
        public double ManualMs=>(Stages.Sum(s=>50.0*s.BuildRows+30.0*s.Probes)+12.0*(Name=="early"?DateRows:FactRows))/1e6;
    }

    static double Median(double[] a) {
        var sorted=a.Order().ToArray();
        return (sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;
    }
    internal static void Train(Func<string,IEnumerable> table,string output) {
        int?[][] Read(string name,params string[] cols){
            var all=new List<int?[]>(); PropertyInfo[]? props=null;
            foreach(var obj in table("dbo."+name)){
                props??=cols.Select(c=>obj.GetType().GetProperty(c)??throw new MissingMemberException(c)).ToArray();
                all.Add(props.Select(p=>p.GetValue(obj) is {} value?(int?)Convert.ToInt32(value):null).ToArray());
            }
            return all.ToArray();
        }
        var facts=Read("FactInternetSales","OrderDateKey","CustomerKey","ProductKey");
        var dates=Read("DimDate","DateKey","FiscalYear");
        var dims=new Dictionary<string,int?[][]>{
            ["DimDate"]=dates, ["DimCustomer"]=Read("DimCustomer","CustomerKey","GeographyKey"),
            ["DimGeography"]=Read("DimGeography","GeographyKey","SalesTerritoryKey"),
            ["DimProduct"]=Read("DimProduct","ProductKey","ProductSubcategoryKey"),
            ["DimProductSubcategory"]=Read("DimProductSubcategory","ProductSubcategoryKey","ProductCategoryKey"),
            ["DimProductCategory"]=Read("DimProductCategory","ProductCategoryKey"),
            ["DimSalesTerritory"]=Read("DimSalesTerritory","SalesTerritoryKey")
        };
        var maps=dims.ToDictionary(p=>p.Key,p=>p.Value.ToDictionary(v=>v[0]!.Value));
        int? Follow(string name,int? key)=>key.HasValue&&maps[name].TryGetValue(key.Value,out var row)?row[1]:null;
        int? Key(string name,int?[] f)=>name switch{
            "DimDate"=>f[0],"DimCustomer"=>f[1],"DimProduct"=>f[2],
            "DimGeography"=>Follow("DimCustomer",f[1]),
            "DimSalesTerritory"=>Follow("DimGeography",Follow("DimCustomer",f[1])),
            "DimProductSubcategory"=>Follow("DimProduct",f[2]),
            "DimProductCategory"=>Follow("DimProductSubcategory",Follow("DimProduct",f[2])),
            _=>throw new ArgumentOutOfRangeException(nameof(name))
        };
        Profile Measure(bool early) {
            string[] order=early?["DimDate","DimCustomer","DimGeography","DimProduct","DimProductSubcategory","DimSalesTerritory","DimProductCategory"]:
                ["DimDate","DimProduct","DimProductSubcategory","DimProductCategory","DimCustomer","DimGeography","DimSalesTerritory"];
            var active=facts;
            var stages=new List<Stage>();
            foreach(var name in order) {
                var right=dims[name].Where(d=>name!="DimDate"||!early||d[1]==2013).Select(d=>d[0]).ToArray();
                var valid=right.ToHashSet();
                var keys=active.Select(f=>Key(name,f)).ToArray();
                var left=new Input(keys); var inner=new Input(right);
                var next=active.Where((_,i)=>keys[i].HasValue&&valid.Contains(keys[i])).ToArray();
                var samples=new List<double>();
                for(int i=0;i<=6;i++){
                    var start=Stopwatch.GetTimestamp();int matches=0;
                    foreach(var pair in Seamless.Linq.Set.JoinPairs(left,inner,static r=>r.Key,static r=>r.Key)) matches++;
                    var ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if(matches!=next.Length)throw new InvalidDataException("Training join lost multiplicity");
                    if(i>0)samples.Add(ms);
                }
                stages.Add(new(name,right.Length,keys.Length,next.Length,samples.ToArray()));
                active=next;
            }
            int?[] years=early?dates.Select(d=>d[1]).ToArray():active.Select(f=>Follow("DimDate",f[0])).ToArray();
            var predicate=new List<double>();
            for(int i=0;i<=6;i++){
                int matches=0; var start=Stopwatch.GetTimestamp();
                foreach(var year in years)if(year==2013)matches++;
                var ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                GC.KeepAlive(matches); if(i>0)predicate.Add(ms);
            }
            return new(early?"early":"current",facts.Length,dates.Length,stages.ToArray(),Median(predicate.ToArray()));
        }
        // Reverse the second training block to expose systematic execution order effects.
        var profiles=new[]{Measure(false),Measure(true),Measure(true),Measure(false)};
        File.WriteAllText(Path.Combine(output,"join-training.json"),JsonSerializer.Serialize(profiles));
    }
}
