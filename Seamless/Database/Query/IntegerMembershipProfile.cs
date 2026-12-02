using System.Diagnostics;
using System.Text.Json;
using Seamless.Execution;

namespace Seamless.Database.Query;

internal sealed record IntegerMembershipProfile(string ComparisonId,Guid DatabaseModuleVersionId,string Runtime,string OperatingSystemVersion,
    string? ProcessorIdentifier,long? ProcessorAffinity,long OuterRows,int InnerRows,long MemoryLimitBytes,int MaximumQueryWorkers,double LinearMilliseconds,double HashMilliseconds){
    internal long? PageBytes{get;init;}
    internal long? SegmentBytes{get;init;}
    internal long? StoreMemoryBytes{get;init;}
    internal void Write(Stream output){
        JsonSerializer.Serialize(output,new{
            schemaVersion=1,candidateId="11",strategy="IntegerMembership",
            codeVersion=new{databaseModuleVersionId=this.DatabaseModuleVersionId},
            environment=new{runtime=this.Runtime,osVersion=this.OperatingSystemVersion,processorIdentifier=this.ProcessorIdentifier,
                affinity=this.ProcessorAffinity is{} mask?$"0x{mask:X}":null},
            profiles=new[]{new{comparisonId=this.ComparisonId,evidence="DirectMeasurement",method="MedianFixedElapsed",unit="ms/operation",
                conditions=new{outerRows=this.OuterRows,innerRows=this.InnerRows,keyType="Int32",comparer="SQL integer equality",
                    inputKind="SqlWhereLiteralList",memoryLimitBytes=this.MemoryLimitBytes,maximumQueryWorkers=this.MaximumQueryWorkers,
                    pageBytes=this.PageBytes,segmentBytes=this.SegmentBytes,storeMemoryBytes=this.StoreMemoryBytes},
                fixedMedians=new{Linear=this.LinearMilliseconds,Hash=this.HashMilliseconds}}}
        });
    }
    internal static IntegerMembershipProfile Read(Stream input,string comparisonId){
        using var document=JsonDocument.Parse(input);
        var root=document.RootElement;
        if(root.GetProperty("schemaVersion").GetInt32()!=1||root.GetProperty("candidateId").GetString()!="11"||
            root.GetProperty("strategy").GetString()!="IntegerMembership"){throw new InvalidDataException("整数の存在判定の校正データを指定してください。");}
        var environment=root.GetProperty("environment");
        var mask=environment.GetProperty("affinity").GetString();
        var profile=root.GetProperty("profiles").EnumerateArray().Single(item=>item.GetProperty("comparisonId").GetString()==comparisonId);
        var shape=profile.GetProperty("conditions");
        if(profile.GetProperty("evidence").GetString()!="DirectMeasurement"||profile.GetProperty("unit").GetString()!="ms/operation"||
            profile.GetProperty("method").GetString()!="MedianFixedElapsed"||shape.GetProperty("keyType").GetString()!="Int32"||
            shape.GetProperty("inputKind").GetString()!="SqlWhereLiteralList"||shape.GetProperty("comparer").GetString()!="SQL integer equality"){
            throw new InvalidDataException("SQL整数リストの固定方式を同じ単位で直接測定した校正値が必要です。");
        }
        var costs=profile.GetProperty("fixedMedians");
        long? OptionalSize(string name)=>shape.TryGetProperty(name,out var size)&&size.ValueKind==JsonValueKind.Number?size.GetInt64():null;
        return new(comparisonId,root.GetProperty("codeVersion").GetProperty("databaseModuleVersionId").GetGuid(),
            environment.GetProperty("runtime").GetString()??"",environment.GetProperty("osVersion").GetString()??"",
            environment.GetProperty("processorIdentifier").GetString(),mask is null?null:Convert.ToInt64(mask,16),
            shape.GetProperty("outerRows").GetInt64(),shape.GetProperty("innerRows").GetInt32(),shape.GetProperty("memoryLimitBytes").GetInt64(),
            shape.GetProperty("maximumQueryWorkers").GetInt32(),costs.GetProperty("Linear").GetDouble(),costs.GetProperty("Hash").GetDouble()){
            PageBytes=OptionalSize("pageBytes"),SegmentBytes=OptionalSize("segmentBytes"),StoreMemoryBytes=OptionalSize("storeMemoryBytes")
        };
    }
    internal static long? ReadAffinity(){
        if(!OperatingSystem.IsWindows()&&!OperatingSystem.IsLinux()){return null;}
        using var process=Process.GetCurrentProcess();
        return process.ProcessorAffinity.ToInt64();
    }
    internal IntegerMembershipStrategy.Route Select(long? outerRows,int innerRows,ExecutionScope scope,DatabaseCalibrationPreference? preference,
        out string reason,out double? linearRelativePercent){
        linearRelativePercent=null;
        long memoryLimit=scope.Budget.MemoryLimitBytes;
        for(var parent=scope.Budget.Parent;parent is not null;parent=parent.Parent){memoryLimit=Math.Min(memoryLimit,parent.MemoryLimitBytes);}
        reason="CalibrationMismatch";
        if(this.DatabaseModuleVersionId!=typeof(SqlQueryEngine).Module.ModuleVersionId||this.Runtime!=Environment.Version.ToString()
            ||this.OperatingSystemVersion!=Environment.OSVersion.VersionString||string.IsNullOrWhiteSpace(this.ProcessorIdentifier)
            ||this.ProcessorIdentifier!=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")
            ||this.ProcessorAffinity is null||this.ProcessorAffinity!=ReadAffinity()){
            reason="CalibrationExpired";
        }else if(outerRows is null){
            reason="UnknownOuterRows";
        }else if(this.OuterRows==outerRows&&this.InnerRows==innerRows&&this.MaximumQueryWorkers==scope.MaximumQueryWorkers
            &&this.MemoryLimitBytes==memoryLimit&&double.IsFinite(this.LinearMilliseconds)&&this.LinearMilliseconds>0
            &&double.IsFinite(this.HashMilliseconds)&&this.HashMilliseconds>0&&!string.IsNullOrWhiteSpace(this.ComparisonId)){
            reason="MeasuredFixedMedian";
            var relative=(this.LinearMilliseconds/this.HashMilliseconds-1)*100;
            if(double.IsFinite(relative)){linearRelativePercent=relative;}
            if(this.LinearMilliseconds<=this.HashMilliseconds){return IntegerMembershipStrategy.Route.Linear;}
            if(preference is not null&&linearRelativePercent<=preference.MaximumLowMemoryDelayPercent){
                reason="WithinLowMemoryDelayTolerance";
                return IntegerMembershipStrategy.Route.Linear;
            }
            return IntegerMembershipStrategy.Route.Hash;
        }
        return IntegerMembershipStrategy.Route.SqlPredicate;
    }
}
