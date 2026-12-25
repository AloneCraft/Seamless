using System.Globalization;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Oracle;

/// <summary>
/// 表の検査の制約(CHECK)を、SeamlessDB の決まりの形へ直す。行を断るかどうかが元と変わる形は、理由を付けて <see cref="NotSupportedException"/> にする。
/// </summary>
/// <param name="columns">取り込んだ後の列。</param>
/// <param name="source">元の列。</param>
internal sealed class OracleRules(IReadOnlyList<ColumnCatalog> columns,IReadOnlyList<OracleColumn> source){
    private enum Kind{Null,Number,Text,Padded,Moment,Other}
    private sealed record Term(SqlServerConstraintExpression Value,Kind Kind,OracleColumn? Column=null);
    // 列が NULL を許さないなどで、答えが決まっている条件。
    private static readonly SqlServerConstraintExpression always=new(SqlConstraintOperation.Int32,Integer:1);
    private static readonly SqlServerConstraintExpression never=new(SqlConstraintOperation.Int32,Integer:0);
    private static NotSupportedException Refuse(string reason)=>new(reason);

    /// <summary>条件を直す。どの行も通る条件なら null を返す。</summary>
    internal SqlServerConstraintExpression? Check(string text){
        var result=this.Condition(OracleSyntaxTree.Condition(text),false);
        if(ReferenceEquals(result,always)){return null;}
        return !ReferenceEquals(result,never)&&this.IsEnforced(result)?result:throw Refuse("取り込んだ後の C# で確かめられない条件です。");
    }
    // LIKE は、型が英数字と記号だけのときに確かめられる。ほかの比較は、共通の部品が決める。
    private bool IsEnforced(SqlServerConstraintExpression rule)=>rule.Operation switch{
        SqlConstraintOperation.And or SqlConstraintOperation.Or=>this.IsEnforced(rule.Left!)&&this.IsEnforced(rule.Right!),
        SqlConstraintOperation.Like or SqlConstraintOperation.NotLike=>SqlServerImportedTableChecks.UnicodeLikeCollation(rule,name=>
            columns.First(column=>column.Name==name).Type is var type?SqlServerImportedTableChecks.ReadTextCollation(type.SqlTypeName,type.Collation):null) is not null,
        _=>SqlServerImportedTableChecks.CanApply(rule,columns)
    };
    // 決まりの形に NOT は無いので、比較の向きを変えて中へ入れる。NULL があるときの「不明」は、向きを変えても不明のまま。
    private SqlServerConstraintExpression Condition(OracleExpression node,bool negated){
        switch(node){
            case OracleNot not:return this.Condition(not.Operand,!negated);
            case OracleBinary{Operator:"AND" or "OR"} logical:return Join(logical.Operator=="AND"!=negated,[this.Condition(logical.Left,negated),this.Condition(logical.Right,negated)]);
            case OracleBinary{Operator:"=" or "<>" or "<" or "<=" or ">" or ">="} comparison:return this.Compare(comparison.Operator,this.Operand(comparison.Left),this.Operand(comparison.Right),negated);
            case OracleBetween between:{
                var value=this.Operand(between.Operand);
                negated=between.Not!=negated;
                return Join(!negated,[this.Compare(">=",value,this.Operand(between.Low),negated),this.Compare("<=",value,this.Operand(between.High),negated)]);
            }
            case OracleInList list:{
                var value=this.Operand(list.Operand);
                negated=list.Not!=negated;
                return Join(negated,list.Items.Select(item=>this.Compare("=",value,this.Operand(item),negated)));
            }
            case OracleLike like:return this.Like(like,like.Not!=negated);
            case OracleIsNull test:return this.IsNull(test,test.Not==negated);
            case OracleCall{Name:"REGEXP_LIKE"}:throw Refuse("正規表現の条件です。");
        }
        throw Refuse("比較、AND、OR、NOT、IS NULL、IN、BETWEEN、LIKE のほかの条件です。");
    }
    private static SqlServerConstraintExpression Join(bool and,IEnumerable<SqlServerConstraintExpression> parts)=>parts.Aggregate((left,right)=>{
        var (absorbing,neutral)=and?(never,always):(always,never);
        if(ReferenceEquals(left,absorbing)||ReferenceEquals(right,neutral)){return left;}
        return ReferenceEquals(right,absorbing)||ReferenceEquals(left,neutral)?right:new(and?SqlConstraintOperation.And:SqlConstraintOperation.Or,left,right);
    });
    private SqlServerConstraintExpression IsNull(OracleIsNull test,bool isNull){
        if(this.Operand(test.Operand) is not{Value.Operation:SqlConstraintOperation.Column,Column:{} column} term){throw Refuse("列のほかの式が NULL かどうかは、確かめられません。");}
        if(column.Marked){return Empty(term,isNull?SqlConstraintOperation.Equal:SqlConstraintOperation.NotEqual);}
        if(!column.Nullable){return isNull?never:always;}
        return new(isNull?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,Left:term.Value);
    }
    // NULL を空の文字列として取り込んだ列が、元の DB で NULL かどうか。
    private static SqlServerConstraintExpression Empty(Term term,SqlConstraintOperation operation)=>term.Kind==Kind.Text?new(operation,new(SqlConstraintOperation.Column,Column:term.Column!.Name),new(SqlConstraintOperation.String,Literal:"",Unicode:true))
        // CHAR の列では、空白だけの値も空の文字列と等しくなる。
        :throw Refuse($"NULL を空の文字列として取り込む列 {term.Column!.Name} が、VARCHAR2、NVARCHAR2、CLOB、NCLOB のどれでもありません。");
    // 元の DB では、NULL との比較は「不明」になり、行を断らない。空の文字列として取り込んだ NULL も、断らないようにする。
    private static SqlServerConstraintExpression Unless(SqlServerConstraintExpression condition,params ReadOnlySpan<Term> terms){
        foreach(var term in terms){
            if(term.Column?.Marked==true){condition=new(SqlConstraintOperation.Or,Empty(term,SqlConstraintOperation.Equal),condition);}
        }
        return condition;
    }
    private SqlServerConstraintExpression Compare(string operation,Term left,Term right,bool negated){
        // NULL との比較はいつも「不明」で、行を断らない。NOT は先に中へ入れてあるので、どの場所でも、通る条件と同じになる。
        if(left.Kind==Kind.Null||right.Kind==Kind.Null){return always;}
        if(left.Kind==Kind.Number&&right is{Column:null,Kind:Kind.Text}){right=Read(right);}
        else if(right.Kind==Kind.Number&&left is{Column:null,Kind:Kind.Text}){left=Read(left);}
        // 定数は CHAR なので、CHAR の列と比べるときだけ、後ろの空白を無視する。
        if(left.Kind==Kind.Padded&&right is{Column:null,Kind:Kind.Text}){right=right with{Kind=Kind.Padded};}
        else if(right.Kind==Kind.Padded&&left is{Column:null,Kind:Kind.Text}){left=left with{Kind=Kind.Padded};}
        if(left.Kind!=right.Kind||left.Kind==Kind.Other||right.Kind==Kind.Other){
            throw Refuse(left.Kind==Kind.Moment||right.Kind==Kind.Moment?"日付の列を、日付の列のほかの値と比べています。":"この2つの値の比べ方を、同じにできません。");
        }
        if(operation is not("=" or "<>")&&(left.Kind is Kind.Text or Kind.Padded||right.Kind is Kind.Text or Kind.Padded)){throw Refuse("文字の大小の比較は、取り込んだ後の C# で確かめられません。");}
        return Unless(new(operation switch{
            "="=>negated?SqlConstraintOperation.NotEqual:SqlConstraintOperation.Equal,
            "<>"=>negated?SqlConstraintOperation.Equal:SqlConstraintOperation.NotEqual,
            "<"=>negated?SqlConstraintOperation.GreaterOrEqual:SqlConstraintOperation.Less,
            "<="=>negated?SqlConstraintOperation.Greater:SqlConstraintOperation.LessOrEqual,
            ">"=>negated?SqlConstraintOperation.LessOrEqual:SqlConstraintOperation.Greater,
            _=>negated?SqlConstraintOperation.Less:SqlConstraintOperation.GreaterOrEqual
        },left.Value,right.Value),left,right);

        static Term Read(Term text)=>decimal.TryParse(text.Value.Literal,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingWhite|NumberStyles.AllowTrailingWhite,CultureInfo.InvariantCulture,out var number)
            &&text.Value.Literal!.Count(char.IsAsciiDigit)<=28?Number(number):throw Refuse("数と、数に直せない文字を比べています。");
    }
    private SqlServerConstraintExpression Like(OracleLike like,bool negated){
        var (value,pattern)=(this.Operand(like.Operand),this.Operand(like.Pattern));
        if(value is not{Kind:Kind.Text,Value.Operation:SqlConstraintOperation.Column,Column:{} column}||pattern is not{Kind:Kind.Text,Column:null}){throw Refuse("LIKE は、VARCHAR2 か NVARCHAR2 の列と、決まった文字の並びだけを比べられます。");}
        // NVARCHAR2 と CLOB の _ は、絵文字の半分に合う。取り込んだ後は、VARCHAR2 と同じで、絵文字の全体に合う。
        var form=OracleReader.Pattern(pattern.Value.Literal!,like.Escape,()=>{if(column.Type.Name!="VARCHAR2"){throw Refuse(column.Type.Name+" の列の LIKE の _ は、絵文字の数え方が違います。");}});
        return Unless(new(negated?SqlConstraintOperation.NotLike:SqlConstraintOperation.Like,value.Value,new(SqlConstraintOperation.String,Literal:form,Unicode:true)),value);
    }

    // ---- 値 ----
    private Term Operand(OracleExpression node)=>node switch{
        OracleName{Parts:[var name]}=>this.Column(name),
        OracleLiteral{Kind:OracleLiteralKind.Null}=>new(new(SqlConstraintOperation.Null),Kind.Null),
        OracleLiteral{Kind:OracleLiteralKind.Text} text=>Words(text.Text),
        OracleLiteral{Kind:OracleLiteralKind.Number} number=>Read(number.Text,1),
        OracleMinus{Operand:OracleLiteral{Kind:OracleLiteralKind.Number} number}=>Read(number.Text,-1),
        OracleLiteral{Kind:OracleLiteralKind.Date or OracleLiteralKind.Timestamp} or OracleCall{Name:"TO_DATE" or "TO_TIMESTAMP"}=>throw Refuse("決まった日付や日時と比べる条件は、取り込んだ後の C# で、まだ確かめられません。"),
        OracleCall{Name:"UPPER",Arguments:[var argument]} when this.Operand(argument) is{Kind:Kind.Text or Kind.Padded,Value.Operation:SqlConstraintOperation.Column} text=>text with{Value=new(SqlConstraintOperation.Upper,Left:text.Value)},
        OracleCall call=>throw Refuse($"関数 {call.Name} を使っています。"),
        _=>throw Refuse("列と定数のほかの値です。")
    };
    private Term Column(string name)=>source.FirstOrDefault(column=>column.Name==name) is{} column?new(new(SqlConstraintOperation.Column,Column:name),column.Type.Name switch{
        "NUMBER"=>Kind.Number,
        "VARCHAR2" or "NVARCHAR2" or "CLOB" or "NCLOB"=>Kind.Text,
        "CHAR" or "NCHAR"=>Kind.Padded,
        "DATE"=>Kind.Moment,
        _=>columns.First(item=>item.Name==name).Type.SqlTypeName=="datetime2"?Kind.Moment:Kind.Other
    },column):throw Refuse($"名前 {name} は、この表の列ではありません。");
    private static Term Words(string text)=>new(new(SqlConstraintOperation.String,Literal:text,Unicode:true),Kind.Text);
    private static Term Read(string text,int sign)=>decimal.TryParse(text,NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out var number)&&text.Count(char.IsAsciiDigit)<=28
        ?Number(sign*number):throw Refuse($"数 {text} は、桁が多すぎます。");
    private static Term Number(decimal number)=>new(OracleTypes.Number(number),Kind.Number);
}
