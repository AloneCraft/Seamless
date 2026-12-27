namespace Seamless.Management.Server;
public sealed partial class ManagementService{
    /// <summary>
    /// 移す前に、元の版のサーバーで終わらせるべき仕事。空なら移せる。
    /// 公開のソースへの書き戻しのように管理領域の外を変える仕事があるので、移行の命令が代わりに続けることはしない。
    /// </summary>
    internal static string[] FindUnfinished(ManagementStore store)=>[
        ..store.PlacementRecords<OperationInfo>("operation").Where(static item=>item.State is OperationState.Running or OperationState.OutcomeUnknown)
            .Select(static item=>$"結果が決まっていない操作があります。DB: {item.Database}、操作: {item.Id:N}。"),
        ..store.PlacementRecords<DatabaseBackupOperation>("databaseBackupOperation").Where(static item=>item.State is OperationState.Running or OperationState.OutcomeUnknown)
            .Select(static item=>$"終わっていないバックアップがあります。DB: {item.Database}。"),
        ..store.PlacementRecords<SolutionPublication>(SolutionPublicationKind)
            .Select(static item=>$"ソースへの書き戻しを待っている公開があります。操作: {item.OperationId:N}。"),
        ..store.PlacementRecords<StoreMoveRecord>(CurrentStoreMoveKind).Where(static item=>item.Status.State=="Pending")
            .Select(static item=>$"終わっていない保存先の移動があります。表: {item.Request.Table}。"),
        ..store.PlacementRecords<StoreReclaimRecord>(StoreReclaimKind).Where(static item=>!item.Completed)
            .Select(static item=>$"片付けていない古い保存先があります。表: {item.Move.Request.Table}。"),
        ..store.PlacementRecords<GenerationPromotion>("generationPromotion").Select(static item=>$"確定していない公開があります。DB: {item.Id}。"),
        ..store.PlacementRecords<DatabaseGenerationRemoval>("databaseGenerationRemoval").Select(static item=>$"終わっていない世代の削除があります。DB: {item.DatabaseId}。")
    ];
}
