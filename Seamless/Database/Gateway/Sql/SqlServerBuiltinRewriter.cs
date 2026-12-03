using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.Gateway.Sql;

// 共通エンジンが式として評価できない SQL Server 固有の組み込みを、文の中で値や式に置き換える。
// SERVERPROPERTY('名前') は値のリテラル、@@SERVICENAME などは定数、sysname は nvarchar(128) にする。
// ERROR_NUMBER() などは CATCH ブロックの中だけ値を持つので、実行器が渡す引数(@__seamless_error_*)に置き換える。
internal static class SqlServerBuiltinRewriter{
    internal const string ErrorNumber="@__seamless_error_number";
    internal const string ErrorMessage="@__seamless_error_message";
    internal const string ErrorSeverity="@__seamless_error_severity";
    internal const string ErrorState="@__seamless_error_state";
    internal const string ErrorLine="@__seamless_error_line";
    internal const string ErrorProcedure="@__seamless_error_procedure";

    // 置き換えたものが無ければ元の文をそのまま返す。
    internal static string Rewrite(TSqlFragment fragment,string sql,Func<short>? connectionDatabaseId=null,Func<string,string>? bindProcedureError=null){
        var visitor=new Visitor(sql,connectionDatabaseId,bindProcedureError);fragment.Accept(visitor);
        var start=fragment.StartOffset;var text=sql.Substring(start,fragment.FragmentLength);
        foreach(var change in visitor.Changes.OrderByDescending(static c=>c.Offset)){
            text=text.Remove(change.Offset-start,change.Length).Insert(change.Offset-start,change.Text);
        }
        return text;
    }

    private static string? ErrorParameter(string name,int parameterCount)=>parameterCount!=0?null:name switch{
        "ERROR_NUMBER"=>ErrorNumber,
        "ERROR_MESSAGE"=>ErrorMessage,
        "ERROR_SEVERITY"=>ErrorSeverity,
        "ERROR_STATE"=>ErrorState,
        "ERROR_LINE"=>ErrorLine,
        "ERROR_PROCEDURE"=>ErrorProcedure,
        _=>null
    };

    private sealed class Visitor(string sql,Func<short>? connectionDatabaseId,Func<string,string>? bindProcedureError):TSqlFragmentVisitor{
        private readonly string sql=sql;
        internal readonly List<(int Offset,int Length,string Text)> Changes=[];
        public override void ExplicitVisit(FunctionCall node){
            if(node.CallTarget is null){
                var name=node.FunctionName.Value.ToUpperInvariant();
                if(connectionDatabaseId is not null){
                    var scalar=ErrorParameter(name,node.Parameters.Count) is{} error&&bindProcedureError is not null
                        ?bindProcedureError(error):ConnectionFunction(name,node);
                    if(scalar is not null){
                        this.Changes.Add((node.StartOffset,node.FragmentLength,scalar));
                        return;
                    }
                    base.ExplicitVisit(node);
                    return;
                }
                string? replacement=ErrorParameter(name,node.Parameters.Count)??(name switch{
                    // 全文検索はインストールされていない扱い。本物でも未インストールなら 0 を返す。
                    "FULLTEXTSERVICEPROPERTY" when node.Parameters.Count==1=>"0",
                    _=>null,
                });
                if(name=="SERVERPROPERTY"&&node.Parameters.Count==1&&node.Parameters[0] is StringLiteral property){
                    replacement=SystemCatalogEmulator.PropertySqlLiteral(property.Value);
                }
                if(replacement is not null){
                    this.Changes.Add((node.StartOffset,node.FragmentLength,replacement));
                    return;
                }
            }
            base.ExplicitVisit(node);
        }
        // IIF(条件, 真, 偽) は共通エンジンが持たないので CASE に直す。中の式も同じ規則で置き換える。
        public override void ExplicitVisit(IIfCall node){
            if(connectionDatabaseId is not null){base.ExplicitVisit(node);return;}
            this.Changes.Add((node.StartOffset,node.FragmentLength,"CASE WHEN "+Rewrite(node.Predicate,this.sql)+" THEN "+Rewrite(node.ThenExpression,this.sql)+" ELSE "+Rewrite(node.ElseExpression,this.sql)+" END"));
        }
        public override void ExplicitVisit(GlobalVariableExpression node){
            if(connectionDatabaseId is not null){
                if(node.Name.Equals("@@VERSION",StringComparison.OrdinalIgnoreCase)){
                    this.Changes.Add((node.StartOffset,node.FragmentLength,"CAST(N'"+SqlServerVersion.Banner+"' AS nvarchar(300))"));
                }
                return;
            }
            string? replacement=node.Name.ToUpperInvariant() switch{
                "@@SERVICENAME"=>"N'"+SqlServerVersion.ServiceName+"'",
                "@@MAX_PRECISION"=>"CAST(38 AS tinyint)",
                _=>null,
            };
            if(replacement is not null){this.Changes.Add((node.StartOffset,node.FragmentLength,replacement));}
        }
        public override void ExplicitVisit(UserDataTypeReference node){
            if(connectionDatabaseId is not null){return;}
            if(node.Name.BaseIdentifier.Value.Equals("sysname",StringComparison.OrdinalIgnoreCase)&&node.Name.SchemaIdentifier is null){
                this.Changes.Add((node.StartOffset,node.FragmentLength,"nvarchar(128)"));
            }
        }

        // 認証済みの SQL では、現在の接続に関する値だけを置き換える。
        private string? ConnectionFunction(string name,FunctionCall node){
            if(name=="SERVERPROPERTY"&&node.Parameters is [StringLiteral property]&&property.Value.Equals("EngineEdition",StringComparison.OrdinalIgnoreCase)){
                return SystemCatalogEmulator.PropertySqlLiteral(property.Value);
            }
            if(node.Parameters.Count!=0){return null;}
            return name switch{
                "DB_ID"=>"CAST("+connectionDatabaseId!().ToString(global::System.Globalization.CultureInfo.InvariantCulture)+" AS smallint)",
                "SCHEMA_ID"=>SystemCatalogEmulator.ProfileDboSchemaId.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
                "SCHEMA_NAME"=>"CAST(N'dbo' AS nvarchar(128))",
                _=>null
            };
        }
    }
}
