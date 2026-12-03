using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Execution;

internal static class BinaryLookupPlacementMeasurements {
    private static readonly string[] Modes=["memory","disk","disk-to-memory"];

    internal static void Run(string source,string directory){
        using var sql=new SqlConnection(source);
        sql.Open();
        using var process=Process.GetCurrentProcess();
        var input=Read("SELECT Id,Payload FROM dbo.HashPlacementDimension ORDER BY Id DESC",
            static reader=>new BinaryLookupPlacement.Row(reader.GetInt32(0),reader.GetInt32(1)));
        if(input.Length!=32768||input.Select(row=>row.Key).Distinct().Count()!=input.Length){
            throw new InvalidDataException("The placement fixture must contain 32,768 unique right keys.");
        }
        foreach(var (view,probe) in new[]{
            ("HashPlacementSparseProbes","ProbeSmall"),("HashPlacementRepeatedProbes","ProbeFixedKeyDomain")
        }){
            var probes=Read($"SELECT Id,KeyId FROM dbo.{probe} ORDER BY Id",
                static reader=>(Id:reader.GetInt32(0),Key:reader.IsDBNull(1)?(int?)null:reader.GetInt32(1)));
            var expected=Read($"SELECT Id,Payload FROM dbo.{view} ORDER BY Id",
                static reader=>(Id:reader.GetInt32(0),Value:reader.GetInt32(1)));
            using var output=new StreamWriter(Path.Combine(directory,view+".binary-placement.jsonl"));
            for(var block=0;block<2;block++){
                for(var sample=0;sample<=8;sample++){
                    var rotation=(block+sample)%Modes.Length;
                    for(var position=0;position<Modes.Length;position++){
                        var mode=Modes[(rotation+((block+sample)%2==0?position:Modes.Length-position))%Modes.Length];
                        using var scope=new ExecutionScope(new(){
                            MemoryLimitBytes=1L<<30, MaximumQueryWorkers=1, TemporaryDirectory=directory
                        });
                        using var sorting=scope.Budget.ReserveMemory((long)input.Length*8+24);
                        var actual=new List<(int Id,int Value)>(probes.Length);
                        var executionId=Guid.NewGuid();
                        var allocated=GC.GetAllocatedBytesForCurrentThread();
                        var cpu=process.TotalProcessorTime;
                        var started=Stopwatch.GetTimestamp();
                        var ordered=(BinaryLookupPlacement.Row[])input.Clone();
                        Array.Sort(ordered,static (left,right)=>left.Key.CompareTo(right.Key));
                        var sorted=Stopwatch.GetTimestamp();
                        using var index=new BinaryLookupPlacement(scope,ordered,mode!="memory");
                        sorting.Dispose();
                        var built=Stopwatch.GetTimestamp();
                        if(mode=="disk-to-memory"&&!index.TryPromote()){
                            throw new InvalidOperationException("The isolated migration did not reserve memory.");
                        }
                        var ready=Stopwatch.GetTimestamp();
                        var outerId=0;
                        Action<int> consume=value=>actual.Add((outerId,value));
                        foreach(var row in probes){
                            outerId=row.Id;
                            index.VisitMatches(row.Key,consume);
                        }
                        var finished=Stopwatch.GetTimestamp();
                        index.Dispose();
                        var released=Stopwatch.GetTimestamp();
                        var allocatedBytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                        var cpuMs=(process.TotalProcessorTime-cpu).TotalMilliseconds;
                        if(!expected.SequenceEqual(actual)){throw new InvalidDataException(view+" values, multiplicity or probe order differ.");}
                        output.WriteLine(JsonSerializer.Serialize(new{
                            executionId, view, block, sample, position, mode, outerRows=probes.Length,
                            innerRows=input.Length, outputRows=actual.Count, matchedSql=true,
                            sortMs=Milliseconds(started,sorted), buildMs=Milliseconds(sorted,built),
                            migrationMs=Milliseconds(built,ready), probeMs=Milliseconds(ready,finished),
                            elapsedMs=Milliseconds(started,finished),releaseMs=Milliseconds(finished,released),
                            elapsedWithReleaseMs=Milliseconds(started,released),cpuMs,allocatedBytes,
                            scope.Budget.PeakMemoryBytes,scope.Budget.PeakTemporaryStorageBytes,
                            scope.Budget.TemporaryReadBytes,scope.Budget.TemporaryWrittenBytes,
                            cacheState="engine file operations measured; OS cache state not forced"
                        }));
                        output.Flush();
                    }
                }
            }
        }

        T[] Read<T>(string text,Func<SqlDataReader,T> project){
            using var command=sql.CreateCommand();
            command.CommandText=text;
            using var reader=command.ExecuteReader();
            var values=new List<T>();
            while(reader.Read()){values.Add(project(reader));}
            return values.ToArray();
        }
    }

    private static double Milliseconds(long start,long end)=>Stopwatch.GetElapsedTime(start,end).TotalMilliseconds;
}
