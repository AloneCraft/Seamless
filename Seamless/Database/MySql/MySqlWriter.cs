using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using System.Globalization;
using System.Text;

namespace Seamless.Database.MySql;

/// <summary>MySQL の SQL を書く。</summary>
internal sealed class MySqlWriter(bool routineParameters=false):SqlWriter{
    internal override string Quote(string name){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return "`"+name.Replace("`","``",StringComparison.Ordinal)+"`";
    }
    internal override string Relation(string schema,string name)=>this.Quote(schema=="dbo"?name:schema+"__"+name);
    private protected override bool Supports(SqlFeature feature)=>false;
    private protected override bool FlattensSelect=>false;
    private protected override string Parameter(string name)=>routineParameters?this.Quote("p_"+name):"@"+name;
    private protected override (string Before,string After) RowLimit(string count,bool percent)=>
        percent?throw new NotSupportedException("割合で先頭の行を取る指定は、MySQL では書けません。"):(""," LIMIT "+count);
    private protected override string Conversion(NativeSqlConversion conversion,string? qualifier)=>throw new NotSupportedException("SQL の型変換を復元できません。");
    private protected override string Operator(NativeSqlOperator expression,string? qualifier)=>throw new NotSupportedException("SQL Server 組み込み関数を他の SQL へ変換できません。");
    private protected override void Compare(NativeBinaryExpression binary,ref string left,ref string right){
        if(binary.SqlCollation is not null||binary.Text is not null){throw new NotSupportedException("文字列比較の SQL Server 照合順序を復元できません。");}
    }
    private protected override string SameText(string left,string right)=>"(CAST("+left+" AS BINARY)=CAST("+right+" AS BINARY))";
    internal override IReadOnlyList<string> Scalar(NativeScalarFunction function)=>throw new NotSupportedException("スカラー関数は、まだ MySQL の形で書けません。");
    internal override string Type(string type,int? capacity=null){
        if(capacity is not null){return "varchar("+capacity.Value.ToString(CultureInfo.InvariantCulture)+") CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";}
        switch(type){
            case "System.Boolean":
            case "Seamless.Database.SqlServer.Types.Bit":return "bit";
            case "System.Byte":return "tinyint unsigned";
            case "System.SByte":return "tinyint";
            case "System.Int16":return "smallint";
            case "System.UInt16":return "smallint unsigned";
            case "System.Int32":return "int";
            case "System.UInt32":return "int unsigned";
            case "System.Int64":return "bigint";
            case "System.UInt64":return "bigint unsigned";
            case "System.String":return "longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            case "System.Char":return "varchar(1) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            case "System.Byte[]":return "longblob";
            case "System.Guid":return "binary(16)";
            default:throw new NotSupportedException("An exact native SQL representation is not implemented for "+type+". Native precision is not reduced automatically.");
        }
    }
    internal override string Literal(object? value){
        if(value is null){return "NULL";}
        if(value is string text){
            var bytes=new UTF8Encoding(false,true).GetBytes(text);return "CONVERT(X'"+Convert.ToHexString(bytes)+"' USING utf8mb4)";
        }
        if(value is bool boolean){if(boolean){return "1";}return "0";}
        if(value is char character){return this.Literal(character.ToString());}
        if(value is byte or sbyte or short or ushort or int or uint or long or ulong){return Convert.ToString(value,CultureInfo.InvariantCulture)!;}
        throw new NotSupportedException("Exact SQL literal conversion is not implemented for "+value.GetType());
    }
    internal override IReadOnlyList<string> Routine(NativeQueryDefinition definition,string select){
        if(!definition.ProcedureStatements.IsDefault){
            throw new NotSupportedException(definition.ProcedureOptions==SqlServerProcedureOptions.None?"文を1つずつ実行する手続きは、まだ SQL Server の形でしか書けません。":"書き込み手続きの SQL 方言または設定を復元できません。");
        }
        if(definition.Query.RecursiveCte is not null){throw new NotSupportedException("この再帰 CTE 手続きの SQL 方言または実行設定を復元できません。");}
        if(!definition.ProcedurePrints.IsDefault){throw new NotSupportedException("PRINT 手続きは SQL Server でのみ復元できます。");}
        if(definition.IsInlineTableFunction){throw new NotSupportedException("インラインテーブル値関数の SQL 方言または行順序を復元できません。");}
        var name=this.Relation(definition.Schema,definition.Name);
        if(definition.IsView){return [this.View(name,definition,select)];}
        if(definition.EmptyResultCheck is not null){throw new NotSupportedException("0行時の通知と THROW は SQL Server でのみ復元できます。");}
        var inputs=string.Join(",",definition.Parameters.Select(parameter=>"IN "+this.Quote("p_"+parameter.Name)+" "+this.Type(parameter.ClrType)));
        return ["CREATE PROCEDURE "+name+"("+inputs+") READS SQL DATA BEGIN "+new MySqlWriter(routineParameters:true).Query(definition.Query)+"; END"];
    }
}
