using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Execution;

namespace Seamless.Database.Query;

internal sealed record IntegerMembershipStrategy(int PredicateOffset,IntegerMembershipStrategy.Route Requested,Action<IntegerMembershipStrategy.Observation>? Observe){
    internal IntegerMembershipProfile? Profile{get;init;}
    internal enum Route{SqlPredicate,Linear,Hash,Automatic}
    internal sealed record Observation(Route Requested,Route Executed,string Reason,long RequestedBytes,long ReservedBytes){
        public string? CalibrationId{get;init;}
        public long? KnownOuterRows{get;init;}
        public Route Selected{get;init;}
    }

    internal void Record(Route executed,string reason,long requestedBytes=0,long reservedBytes=0,Route? selected=null,long? knownOuterRows=null,
        DatabaseCalibrationPreference? preference=null,double? linearRelativePercent=null){
        var chosen=selected??executed;
        this.Observe?.Invoke(new(this.Requested,executed,reason,requestedBytes,reservedBytes){
            CalibrationId=this.Profile?.ComparisonId,KnownOuterRows=knownOuterRows,Selected=chosen
        });
        if(QueryProfiler.Current is not{} profiler){return;}
        var values=new List<OptimizationDecisionValue>{
            new("RequestedMemory",requestedBytes,"bytes","Observed"),
            new("ReservedMemory",reservedBytes,"bytes","Observed"),
        };
        if(knownOuterRows is{} outer){values.Add(new("LeftInputRows",outer,"rows","Observed"));}
        if(preference is not null){
            values.Add(new("MaximumLowMemoryDelayPercent",preference.MaximumLowMemoryDelayPercent,"%","Configured"));
        }
        if(this.Profile is{} profile&&(reason is "MeasuredFixedMedian" or "WithinLowMemoryDelayTolerance" or "ReservationDenied")&&this.Requested==Route.Automatic){
            values.Add(new("RightInputValues",profile.InnerRows,"values","Observed"));
            values.Add(new("LinearElapsed",profile.LinearMilliseconds,"ms","PriorMeasurement"));
            values.Add(new("HashElapsed",profile.HashMilliseconds,"ms","PriorMeasurement"));
        }
        if(linearRelativePercent is{} percent){values.Add(new("LinearRelativeToHashPercent",percent,"%","DerivedFromPriorMeasurement"));}
        var chosenName=chosen.ToString();
        OptimizationDecisionCandidate[] candidates=[new(chosenName,"Selected",reason)];
        if(this.Requested==Route.Automatic){
            if(chosen==Route.SqlPredicate){
                candidates=[new(chosenName,"Selected",reason),new("Linear","Excluded",reason),new("Hash","Excluded",reason)];
            }else{
                var alternative=chosen==Route.Linear?"Hash":"Linear";
                candidates=[new(chosenName,"Selected",reason),new(alternative,"Available",reason)];
            }
        }
        profiler.RecordDecision(new("IntegerMembership",this.PredicateOffset.ToString(CultureInfo.InvariantCulture),executed.ToString(),reason,
            candidates){
            SelectedRoute=chosenName,CalibrationId=this.Profile?.ComparisonId,Calibration=values.ToArray(),
            CalibrationPolicyRevision=preference?.Revision
        });
    }
}

internal sealed partial class QueryBinder{
    private BoundSource BindIntegerMembershipComparison(BoundSource source,InPredicate membership,Func<EvalFrame,bool?> predicate,IntegerMembershipStrategy comparison,bool requireMeasuredStore=false){
        if(comparison.Requested==IntegerMembershipStrategy.Route.SqlPredicate){return Original("Fixed");}
        if(membership.Expression is not ColumnReferenceExpression column||membership.Subquery is not null){return Original("RequiresLocalColumnAndList");}
        var ordinal=-1;
        for(var index=0;index<source.Columns.Count;index++){
            if(MatchesColumn(source.Columns[index],column.MultiPartIdentifier.Identifiers)){ordinal=index;break;}
        }
        if(ordinal<0||source.Columns[ordinal].Column.Type is not {Name:"int",ClrType:var type}||type!=typeof(int)){return Original("RequiresInt32Column");}
        var keys=new List<int>(membership.Values.Count);
        var hasNull=false;
        foreach(var item in membership.Values){
            if(item is NullLiteral){hasNull=true;continue;}
            if(item is not IntegerLiteral literal||!int.TryParse(literal.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var key)){return Original("RequiresInt32Literals");}
            keys.Add(key);
        }
        var values=keys.ToArray();
        var negated=membership.NotDefined;
        var innerRows=membership.Values.Count;
        if(comparison.Requested==IntegerMembershipStrategy.Route.Automatic&&(hasNull||negated)){
            return Original("UnmeasuredLiteralShape");
        }
        return new(source.Columns,Filter);

        BoundSource Original(string reason)=>new(source.Columns,(execution,outer)=>OriginalRows(execution,outer,reason));
        IEnumerable<object?[]> OriginalRows(QueryExecution execution,object?[]? outer,string reason,long? knownOuterRows=null,
            DatabaseCalibrationPreference? preference=null){
            comparison.Record(IntegerMembershipStrategy.Route.SqlPredicate,reason,knownOuterRows:knownOuterRows,preference:preference);
            foreach(var row in source.Rows(execution,outer)){
                if(predicate(new(row,outer,execution))==true){yield return row;}
            }
        }

        IEnumerable<object?[]> Filter(QueryExecution execution,object?[]? outer){
            ResourceReservation? reservation=null;
            long bytes=0;
            var selected=comparison.Requested;
            long? knownOuterRows=null;
            DatabaseCalibrationPreference? preference=null;
            double? linearRelativePercent=null;
            var reason="Fixed";
            if(selected==IntegerMembershipStrategy.Route.Automatic){
                preference=source.ReadCalibrationPreference?.Invoke();
                knownOuterRows=source.ReadKnownRowCount?.Invoke();
                if(requireMeasuredStore&&source.MatchesMembershipStore!(comparison.Profile!)!=true){
                    foreach(var row in OriginalRows(execution,outer,"StoreShapeMismatch",knownOuterRows,preference)){yield return row;}
                    yield break;
                }
                reason="MissingCalibration";
                selected=comparison.Profile?.Select(knownOuterRows,innerRows,execution.Scope,preference,out reason,out linearRelativePercent)
                    ??IntegerMembershipStrategy.Route.SqlPredicate;
                if(selected==IntegerMembershipStrategy.Route.SqlPredicate){
                    foreach(var row in OriginalRows(execution,outer,reason,knownOuterRows,preference)){yield return row;}
                    yield break;
                }
            }
            if(selected==IntegerMembershipStrategy.Route.Hash){
                // キーは既に計画が持つ。実行ごとに確保するのは同じ長さのint配列2本（ヘッダー・整列を含む）。
                bytes=64L+2L*sizeof(int)*values.Length;
                try{reservation=execution.Scope.Budget.ReserveMemory(bytes);}
                catch(ResourceLimitException error) when(error.Kind==ResourceLimitKind.Memory){
                    // 競合も含む親予算の拒否。直下の線形分岐で予約量と拒否理由を記録する。
                }
            }
            using(reservation){
                if(reservation is null){
                    comparison.Record(IntegerMembershipStrategy.Route.Linear,bytes==0?reason:"ReservationDenied",bytes,selected:selected,
                        knownOuterRows:knownOuterRows,preference:preference,linearRelativePercent:linearRelativePercent);
                    foreach(var row in source.Rows(execution,outer)){
                        if(row[ordinal] is int key
                            ?Matches(Array.IndexOf(values,key)>=0)
                            :predicate(new(row,outer,execution))==true){yield return row;}
                    }
                    yield break;
                }
                var heads=new int[values.Length];
                var next=new int[values.Length];
                for(var index=0;index<values.Length;index++){
                    var bucket=(uint)values[index]%(uint)heads.Length;
                    next[index]=heads[bucket];
                    heads[bucket]=index+1;
                }
                comparison.Record(IntegerMembershipStrategy.Route.Hash,reason,bytes,bytes,selected,knownOuterRows,preference,linearRelativePercent);
                foreach(var row in source.Rows(execution,outer)){
                    if(row[ordinal] is int key?Matches(Contains(key)):predicate(new(row,outer,execution))==true){yield return row;}
                }
                bool Contains(int key){
                    if(heads.Length==0){return false;}
                    for(var link=heads[(uint)key%(uint)heads.Length];link!=0;link=next[link-1]){
                        if(values[link-1]==key){return true;}
                    }
                    return false;
                }
            }
        }
        bool Matches(bool found)=>negated?!found&&!hasNull:found;
    }
}
