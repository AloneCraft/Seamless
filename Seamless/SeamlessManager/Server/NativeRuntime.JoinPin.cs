using System.Collections.Immutable;
using Seamless.Database;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private const string JoinPinsKind="join-route-pins";
    private static string JoinPinsKey(DefinitionVersion version)=>FormattableString.Invariant($"{version.Definition.Id}:{version.Version}:{version.ArtifactHash}");

    private JoinRoutePin[] ReadJoinPins(DefinitionVersion version)=>this.store.Read<JoinRoutePin[]>(JoinPinsKind,JoinPinsKey(version))??[];

    private static ImmutableDictionary<string,ImportedJoinComparisonMode> CompileJoinPins(JoinRoutePin[] pins)=>pins.ToImmutableDictionary(
        item=>item.Site,item=>item.Route switch{
            nameof(ImportedJoinComparisonMode.Hash)=>ImportedJoinComparisonMode.Hash,
            nameof(ImportedJoinComparisonMode.PrimaryKey)=>ImportedJoinComparisonMode.PrimaryKey,
            _=>throw new InvalidDataException("保存された結合方式が不正です。")
        },StringComparer.Ordinal);

    private static void PublishJoinPins(DatabaseContainer database,JoinRoutePin[] pins){
        if(pins.Length!=0){database.ExecutionResources.Budget.PublishJoinPins(database.GetType().Assembly,CompileJoinPins(pins));}
    }

    private JoinRoutePin? ChangeJoinPin(DefinitionVersion version,string objectId,JoinBenchmarkSelection selection,string site,
        JoinRoutePin[] pins,JoinRoutePin? current,JoinBenchmarkRecord? saved,DatabaseContainer database,JoinRoutePinChange change,
        Action? authorize,CancellationToken cancellation){
        if(change.ExpectedPinId!=current?.Id){throw new ManagementException("Conflict","固定設定が変わりました。計画を開き直してください。");}
        JoinRoutePin? next=null;
        if(change.Route is {} route){
            var actual=route switch{
                nameof(ImportedJoinComparisonMode.Hash)=>nameof(ImportedJoinLookupRoute.HashComparison),
                nameof(ImportedJoinComparisonMode.PrimaryKey)=>nameof(ImportedJoinLookupRoute.PrimaryKey),
                _=>throw new ManagementException("InvalidRequest","固定する結合方式を指定してください。")
            };
            if(saved is null||change.BenchmarkId!=saved.Id||saved.Site!=site||saved.NodeId!=selection.NodeId||saved.PlanKey!=selection.PlanKey){
                throw new ManagementException("Conflict","この条件で保存した比較結果を開き直してください。");
            }
            var trials=saved.Result.Trials.Where(item=>item.Mode==route).ToArray();
            if(trials.Length==0||trials.Any(item=>item.Route!=actual)){
                throw new ManagementException("Unsupported","この読み取りで実行を確認した方式を選んでください。");
            }
            next=new(Guid.NewGuid(),objectId,selection.PlanKey,selection.NodeId,site,route,saved.Id,DateTimeOffset.UtcNow);
        }else if(change.BenchmarkId is not null||current is null){
            throw new ManagementException("InvalidRequest","解除する固定設定を指定してください。");
        }
        var remaining=pins.Where(item=>item.Site!=site);
        var updated=next is null?remaining.ToArray():remaining.Append(next).ToArray();
        var configuration=CompileJoinPins(updated);
        this.store.Write(()=>{
            cancellation.ThrowIfCancellationRequested();
            authorize?.Invoke();
            var active=this.store.Read<DefinitionVersion>("active",version.Definition.Id);
            if(active?.Version!=version.Version||active.ArtifactHash!=version.ArtifactHash){
                throw new ManagementException("SchemaMismatch","公開版が変わりました。計画を開き直してください。");
            }
            this.store.Put(JoinPinsKind,JoinPinsKey(version),updated);
        });
        database.ExecutionResources.Budget.PublishJoinPins(database.GetType().Assembly,configuration);
        return next;
    }
}
