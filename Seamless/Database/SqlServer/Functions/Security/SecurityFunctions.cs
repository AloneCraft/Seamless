using System.Reflection;

namespace Seamless.Database.SqlServer.Functions;
/// <summary>接続者と権限の関数。値は <see cref="SqlSession"/> が持つ(Seamless では Gateway の利用者の情報から作る)。</summary>
public static class SecurityFunctions{
    private static readonly AsyncLocal<RoutineScope?> currentRoutine=new();

    /// <summary>生成 C# の SQL Server 復元専用関数を、SeamlessDB で所有者として実行することを禁止する。</summary>
    public static void RequireSqlServerOwnerExecution()=>throw new Query.SqlQueryException(
        "This function requires SQL Server EXECUTE AS OWNER and cannot run in SeamlessDB.",40515);

    /// <summary>復元専用の C# 定義に履歴参照を保持する。SeamlessDB の現在表で代用しない。</summary>
    public static global::Seamless.Collections.ISet<TRow> RestoreTemporalAsOf<TRow>(global::Seamless.Collections.ISet<TRow> rows,DateTime? timestamp)=>
        throw new Query.SqlQueryException("FOR SYSTEM_TIME AS OF requires SQL Server.",40515);

    /// <summary>カーソルを使う履歴更新取得の型付き定義。復元後の SQL Server で実行する。</summary>
    public static ResultSet RestoreTemporalChanges(string program,DateTime? lastCutoff,DateTime? newCutoff)=>
        throw new Query.SqlQueryException("Temporal change procedures require SQL Server.",40515);

    /// <summary>SQL Server のシーケンス保守手続きを復元するための定義。</summary>
    public static ResultSet RestoreSequenceMaintenance(string program,params string?[] arguments)=>
        throw new Query.SqlQueryException("SQL Server sequence maintenance must run in SQL Server.",40515);

    /// <summary>所有者実行の手続きで、直前の結果が0行のときに通知と THROW を復元する。</summary>
    public static ResultSet RestoreEmptyResultCheck(ResultSet result,string notice,int number,string message,int state)=>
        throw new Query.SqlQueryException("The SQL Server result check must run in SQL Server.",40515);

    /// <summary>暦年の不足分を補う日付ディメンションの取引を SQL Server に復元する。</summary>
    public static ResultSet RestoreDateDimensionPopulation(string program,int? year)=>
        throw new Query.SqlQueryException("The date dimension population procedure must run in SQL Server.",40515);

    /// <summary>ステージング表の履歴データを移行する SQL Server の取引を復元する。</summary>
    public static ResultSet RestoreStagedDimensionMigration(string program)=>
        throw new Query.SqlQueryException("The staged dimension migration must run in SQL Server.",40515);

    /// <summary>ステージング表からファクトにキーを解決して投入する SQL Server の取引を復元する。</summary>
    public static ResultSet RestoreStagedFactMigration(string program)=>
        throw new Query.SqlQueryException("The staged fact migration must run in SQL Server.",40515);

    /// <summary>取り込み履歴を開始し、新しいキーを返す SQL Server の手続きを復元する。</summary>
    public static ResultSet RestoreLineageAllocation(string table,string resultColumn,string? tableName,DateTime? cutoff)=>
        throw new Query.SqlQueryException("The lineage allocation procedure must run in SQL Server.",40515);

    /// <summary>ETL の締め時刻・ファクト・ディメンションの初期行を SQL Server に復元する。</summary>
    public static ResultSet RestoreEtlReseed(string program)=>
        throw new Query.SqlQueryException("The ETL reseed procedure must run in SQL Server.",40515);

    /// <summary>PolyBase の機能判定と外部表の構成を SQL Server に復元する。</summary>
    public static ResultSet RestorePolybaseConfiguration(string program)=>
        throw new Query.SqlQueryException("The PolyBase configuration procedure must run in SQL Server.",40515);

    /// <summary>ファクト表のパーティションと列ストア構成を SQL Server に復元する。</summary>
    public static ResultSet RestorePartitionedColumnstoreConfiguration(string program)=>
        throw new Query.SqlQueryException("The partitioned columnstore configuration must run in SQL Server.",40515);

    /// <summary>引数なしの手続き呼び出しを宣言順に SQL Server へ復元する。</summary>
    public static ResultSet RestoreProcedureSequence((string Schema,string Procedure)[] calls,bool executeStatisticsAsDbo=false)=>
        throw new Query.SqlQueryException("The procedure sequence must run in SQL Server.",40515);

    /// <summary>ステージング表のメモリ最適化手続きを SQL Server に復元する。</summary>
    public static ResultSet RestoreInMemoryConfiguration(string program)=>
        throw new Query.SqlQueryException("The In-Memory OLTP configuration must run in SQL Server.",40515);

    /// <summary>売上表の行生成、キーと索引の再構成を SQL Server に復元する。</summary>
    public static ResultSet RestoreLargeSalePopulation(string program,long? estimatedRows)=>
        throw new Query.SqlQueryException("The large sale population procedure must run in SQL Server.",40515);

    /// <summary>TPC_C の在庫照会の取引と結果セットを SQL Server に復元する。</summary>
    public static ResultSet RestoreStockLevel(int historyLength,int? warehouse,int? district,int? threshold)=>
        throw new Query.SqlQueryException("The stock level procedure must run in SQL Server.",40515);

    /// <summary>公開 C# に記録した取引手続きの型付き構文を SQL Server へ復元する。</summary>
    public static ResultSet RestoreTransactionalProcedure(string program,params object?[] arguments)=>
        throw new Query.SqlQueryException("The transactional procedure must run in SQL Server.",40515);

    /// <summary>ロールの作成やメンバー追加の定義を SQL Server に復元する。</summary>
    public static ResultSet RestoreRoleMaintenance(bool addMember,params string?[] principals)=>
        throw new Query.SqlQueryException("Role maintenance must run in SQL Server.",40515);

    /// <summary>ポリシーと述語関数を順に外す定義を SQL Server に復元する。</summary>
    public static ResultSet RestorePolicyRemoval((string Schema,string Name) policy,(string Schema,string Name) function)=>
        throw new Query.SqlQueryException("Policy removal must run in SQL Server.",40515);

    /// <summary>公開 C# の述語関数と型付きポリシーから SQL Server の設定手続きを復元する。</summary>
    public static ResultSet RestorePolicyApplication(string program)=>
        throw new Query.SqlQueryException("Policy application must run in SQL Server.",40515);

    /// <summary>監査対象と操作から SQL Server の監査設定手続きを復元する。</summary>
    public static ResultSet RestoreAuditMaintenance(string program)=>
        throw new Query.SqlQueryException("Audit maintenance must run in SQL Server.",40515);

    /// <summary>全文索引と検索手続きの型付き定義から SQL Server の設定手続きを復元する。</summary>
    public static ResultSet RestoreFullTextConfiguration(string program)=>
        throw new Query.SqlQueryException("Full-text configuration must run in SQL Server.",40515);

    /// <summary>SQL Server 上のダイアグラム関連オブジェクトを調べる関数を復元する。</summary>
    public static int RestoreDiagramObjectFlags((string Object,int Value)[] flags)=>
        throw new Query.SqlQueryException("Diagram object flags must run in SQL Server.",40515);

    /// <summary>現在の公開 DB の表と手続きの存在から、ダイアグラムのビット値を返す。</summary>
    public static int DiagramObjectFlags<TDatabase>((string Object,int Value)[] flags) where TDatabase:DatabaseContainer{
        var result=0;
        foreach(var flag in flags){
            if(DiagramObjects<TDatabase>.Names.Contains(flag.Object)){result|=flag.Value;}
        }
        return result;
    }

    private static class DiagramObjects<TDatabase> where TDatabase:DatabaseContainer{
        internal static readonly HashSet<string> Names=ReadNames();

        private static HashSet<string> ReadNames(){
            var database=typeof(TDatabase);
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var table in DatabaseTableDeclaration.Read(database)){
                var schema=DatabaseNames.SchemaOf(table);
                names.Add((schema.Length==0?"dbo":schema)+"."+DatabaseNames.TableOf(table));
            }
            foreach(var type in database.Assembly.GetTypes().Where(type=>type.Namespace==database.Namespace+".Procedures")){
                foreach(var method in type.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly)){
                    if(!method.IsDefined(typeof(ProcedureAttribute),false)
                        ||method.GetParameters().FirstOrDefault()?.ParameterType is not{} receiver
                        ||receiver.DeclaringType!=database&&DatabaseNames.ReaderDatabase(receiver)!=database
                        ||DatabaseNames.ReceiverSchema(receiver) is not{} schema){continue;}
                    names.Add(schema+"."+DatabaseNames.Of(method));
                }
            }
            return names;
        }
    }

    /// <summary>取引表の分割関数、分割方式と索引再配置を公開 C# から復元する。</summary>
    public static ResultSet RestoreTransactionPartitionMaintenance(string program)=>
        throw new Query.SqlQueryException("Transaction partition maintenance must run in SQL Server.",40515);

    /// <summary>データ生成用の関数と手続きの導入を SQL Server に復元する。</summary>
    public static ResultSet RestoreSimulationInstallation(string program)=>
        throw new Query.SqlQueryException("Installing data simulation routines requires SQL Server.",40515);

    /// <summary>倉庫テーブルと Web 手続きのメモリ最適化構成を SQL Server に復元する。</summary>
    public static ResultSet RestoreWarehouseInMemoryConfiguration(string program)=>
        throw new Query.SqlQueryException("Configuring memory-optimized warehouse tables requires SQL Server.",40515);

    /// <summary>期間と履歴表の関連付けを再開する定義を SQL Server に復元する。</summary>
    public static ResultSet RestoreTemporalReactivation(string program)=>
        throw new Query.SqlQueryException("Temporal table reactivation must run in SQL Server.",40515);

    /// <summary>データ投入中の履歴退避を行う SQL Server の時間テーブル停止手続きを復元する。</summary>
    public static ResultSet RestoreTemporalDeactivation(string program)=>
        throw new Query.SqlQueryException("Temporal table deactivation must run in SQL Server.",40515);

    /// <summary>データ投入用の手続きと関数を取り外す定義を SQL Server に復元する。</summary>
    public static ResultSet RestoreSimulationCleanup(string[] procedures,string function)=>
        throw new Query.SqlQueryException("Data load simulation cleanup must run in SQL Server.",40515);

    /// <summary>SQL Server の列ストア索引構成を型付き定義から復元する。</summary>
    public static ResultSet RestoreColumnstoreMaintenance(string program)=>
        throw new Query.SqlQueryException("Columnstore maintenance must run in SQL Server.",40515);

    /// <summary>キーによる更新、関連行の挿入、失敗時のログを SQL Server の手続きとして復元する。</summary>
    public static ResultSet RestoreKeyedUpdate(string program,params object?[] arguments)=>
        throw new Query.SqlQueryException("The keyed update procedure must run in SQL Server.",40515);

    /// <summary>認可された生成 SQL 関数が実行されている DB の利用者名。</summary>
    public static string GeneratedRoutineUserName()=>RequireRoutine().UserName();

    /// <summary>認可された生成 SQL 関数を呼び出した接続のセッション値。</summary>
    public static object? GeneratedRoutineSessionValue(string? key)=>RequireRoutine().SessionValue(key);

    /// <summary>認可された生成 SQL 関数で、対象 DB の固定ロールへの所属を確認する。</summary>
    public static int? GeneratedRoutineFixedRole(string? role)=>GeneratedRoutineRole(role);

    /// <summary>認可された生成 SQL 関数で、対象 DB のロールへの直接所属を確認する。</summary>
    public static int? GeneratedRoutineRole(string? role)=>RequireRoutine().Role(role);

    /// <summary>生成した IS_MEMBER の DB ロールへの所属を確認する。</summary>
    public static int? GeneratedRoutineIsMember(string? role)=>RequireRoutine().Role(role);

    /// <summary>認可された生成 SQL 関数を呼んだ主体にホストが登録した SQL ログイン名。</summary>
    public static string GeneratedRoutineOriginalLogin()=>RequireRoutine().OriginalLogin();

    internal static IDisposable EnterGeneratedRoutine(Func<string> userName,Func<string?,object?> sessionValue,Func<string?,int?> role,Func<string> originalLogin){
        var scope=new RoutineScope(currentRoutine.Value,userName,sessionValue,role,originalLogin);
        currentRoutine.Value=scope;
        return scope;
    }

    private static RoutineScope RequireRoutine()=>currentRoutine.Value is{Active:true} scope?scope
        :throw new Query.SqlQueryException("The function requires an authenticated SQL routine context.",40515);

    private sealed class RoutineScope(RoutineScope? previous,Func<string> userName,Func<string?,object?> sessionValue,Func<string?,int?> role,Func<string> originalLogin):IDisposable{
        private bool active=true;
        internal bool Active=>Volatile.Read(ref this.active);
        internal readonly Func<string> UserName=userName;
        internal readonly Func<string?,object?> SessionValue=sessionValue;
        internal readonly Func<string?,int?> Role=role;
        internal readonly Func<string> OriginalLogin=originalLogin;
        public void Dispose(){Volatile.Write(ref this.active,false);currentRoutine.Value=previous;}
    }

    /// <summary>USER_NAME()。引数つき(利用者の番号)は扱わない。</summary>
    [SqlFunction("USER_NAME")][SqlFunction("CURRENT_USER")][SqlFunction("SESSION_USER")][SqlFunction("USER")]
    public static string UserName(SqlSession session)=>session.UserName;
    /// <summary>ORIGINAL_LOGIN。</summary>
    [SqlFunction("ORIGINAL_LOGIN")][SqlFunction("SUSER_SNAME")][SqlFunction("SYSTEM_USER")]
    public static string OriginalLogin(SqlSession session)=>session.OriginalLogin;
    /// <summary>IS_MEMBER。属していれば 1、いなければ 0。</summary>
    [SqlFunction("IS_MEMBER")]
    public static int? IsMember(SqlSession session,string? groupOrRole){
        if(groupOrRole is null){
            return null;
        }
        if(session.Roles.Contains(groupOrRole)){
            return 1;
        }
        return 0;
    }
    /// <summary>IS_ROLEMEMBER。member を省くと今の利用者。他の利用者を聞かれたら、分からないので NULL。</summary>
    [SqlFunction("IS_ROLEMEMBER")]
    public static int? IsRoleMember(SqlSession session,string? role,string? member=null){
        if(role is null){
            return null;
        }
        if(member is not null&&!member.Equals(session.UserName,StringComparison.OrdinalIgnoreCase)){
            return null;
        }
        if(session.Roles.Contains(role)){
            return 1;
        }
        return 0;
    }
    /// <summary>SESSION_CONTEXT。置かれていなければ NULL。</summary>
    [SqlFunction("SESSION_CONTEXT")]
    public static object? SessionContext(SqlSession session,string? key){
        if(key is null){
            return null;
        }
        session.SessionContext.TryGetValue(key,out var value);
        return value;
    }
}
