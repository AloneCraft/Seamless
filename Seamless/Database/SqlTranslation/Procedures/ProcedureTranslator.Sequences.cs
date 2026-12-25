using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Database.SqlTranslation;

/// <summary>順序から次の番号を出す NEXT VALUE FOR を、手続きの窓口の NextValue にする。</summary>
/// <remarks>
/// 番号を出す回数が元と同じになる所だけを変換する。SQL Server も、並べ替え・DISTINCT・TOP・CASE・副問い合わせの中では認めない。
/// 文が失敗したときに使い終わる番号の数は、元と違うことがある。欠番の数は、SQL Server でも決まっていない。
/// </remarks>
internal sealed partial class ProcedureTranslator{
    // 番号を出してよいと確かめた所。
    private readonly HashSet<NextValueForExpression> numbers=[];

    private void CheckSequences(TSqlStatement statement){
        if(statement is BeginEndBlockStatement or TryCatchStatement){return;}
        if(statement is IfStatement or WhileStatement){
            TSqlFragment condition=statement is IfStatement branch?branch.Predicate:((WhileStatement)statement).Predicate;
            if(Numbers(condition) is [var tested,..]){throw Unsupported(tested,"条件の中の NEXT VALUE FOR は変換できません。先に変数へ入れてください。");}
            return;
        }
        var found=Numbers(statement);
        if(found.Count==0){return;}
        if(found.FirstOrDefault(static number=>number.OverClause is not null) is{} ordered){throw Unsupported(ordered,"順番を OVER で決める NEXT VALUE FOR は変換できません。");}
        // 1行の値を作る部分ごと。同じ順序は、1行の中では同じ番号になる。
        TSqlFragment[] rows=statement switch{
            DeclareVariableStatement or SetVariableStatement=>[],
            SelectStatement{QueryExpression:QuerySpecification query} when query.SelectElements.OfType<SelectSetVariable>().Any()=>
                query.FromClause is null?[]:throw Unsupported(found[0],"表を読む SELECT で、NEXT VALUE FOR を変数へ入れる形は変換できません。"),
            InsertStatement{InsertSpecification.InsertSource:ValuesInsertSource values}=>[..values.RowValues],
            SelectStatement or InsertStatement or UpdateStatement=>[statement],
            _=>throw Unsupported(found[0],"この文の中の NEXT VALUE FOR は変換できません。")
        };
        foreach(var row in rows){
            if(Numbers(row).GroupBy(number=>this.SequenceName(number),StringTupleComparer).FirstOrDefault(static group=>group.Count()>1) is{} repeated){
                throw Unsupported(repeated.Last(),$"1行の中で、同じ順序 {repeated.Key.Schema}.{repeated.Key.Name} の番号を2回使う形は変換できません。先に変数へ入れてください。");
            }
        }
        this.numbers.UnionWith(found);
    }

    private static readonly IEqualityComparer<(string Schema,string Name)> StringTupleComparer=EqualityComparer<(string Schema,string Name)>.Create(
        static (left,right)=>left.Schema.Equals(right.Schema,StringComparison.OrdinalIgnoreCase)&&left.Name.Equals(right.Name,StringComparison.OrdinalIgnoreCase),
        static name=>StringComparer.OrdinalIgnoreCase.GetHashCode(name.Name));
    private (string Schema,string Name) SequenceName(NextValueForExpression number)=>
        (number.SequenceName.SchemaIdentifier?.Value??this.catalog.DefaultSchema,number.SequenceName.BaseIdentifier.Value);

    private BoundExpression NextNumber(NextValueForExpression next){
        if(!this.numbers.Contains(next)){throw Unsupported(next,"この位置の NEXT VALUE FOR は変換できません。");}
        if(next.SequenceName.DatabaseIdentifier is not null||next.SequenceName.ServerIdentifier is not null){throw Unsupported(next,"別のデータベースの順序は変換できません。");}
        var (schema,name)=this.SequenceName(next);
        if(this.database?.Sequence(schema,name) is not{Options:{} options} sequence){throw Unsupported(next,$"順序 {schema}.{name} が見つかりません。");}
        if(options.TypeSchema is not null){throw Unsupported(next,$"順序 {schema}.{name} の型は、利用者が付けた別の名前なので変換できません。");}
        var type=options.TypeName.ToLowerInvariant() switch{
            "tinyint" or "smallint" or "int" or "bigint"=>new SqlTypeDescriptor(options.TypeName.ToLowerInvariant()),
            "decimal" or "numeric"=>SqlTypeRules.Decimal(options.Precision,0),
            _=>throw Unsupported(next,$"型 {options.TypeName} の順序は変換できません。")
        };
        var number=CSharpEmitter.OutputType(type);
        return new BoundLiteral($"({number}){Window}.NextValue<{number.TrimEnd('?')}>({CSharpNames.String(sequence.Schema)},{CSharpNames.String(sequence.Name)})",type);
    }

    private static List<NextValueForExpression> Numbers(TSqlFragment part){
        var usage=new SequenceUsage();
        part.Accept(usage);
        return usage.Found;
    }
    private sealed class SequenceUsage:TSqlFragmentVisitor{
        internal List<NextValueForExpression> Found{get;}=[];
        public override void Visit(NextValueForExpression node)=>this.Found.Add(node);
    }
}
