using System.Collections.Frozen;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Oracle;

// CATCH の中の ERROR_NUMBER() と ERROR_STATE() と ERROR_MESSAGE()。
// SQLCODE と SQLERRM は SQL の文の中で読めないので、CATCH の最初で SQL Server の番号に直し、変数に持つ。
internal sealed partial class OracleWriter{
    // 計算と変換の失敗は、Oracle の番号からは、SQL Server のどの番号になるかが決まらない。
    // 長すぎる値の 8152 は、SQL Server の互換の設定によって 2628 に変わる。
    private static readonly FrozenSet<int> undecidedNumbers=FrozenSet.Create(220,232,234,235,237,241,242,244,245,248,289,517,535,536,537,3623,8114,8115,8152,8169);
    // 長い文字(CLOB)か、つないだ文字が、短い文字の型に入りきらない。
    private const int tooLongForText=-22835,tooLongToJoin=-1489;
    // 利用者が付ける番号の始まり。これより小さい番号は、DB が付ける。
    private const int firstUserNumber=50000;
    /// <summary>一意の索引の、Oracle での名前。重なったときの番号が、一意の制約(2627)と違う(2601)。</summary>
    internal IReadOnlyList<(string Schema,string Table,string Name)> UniqueIndexes{private get;init;}=[];
    // 今書いている CATCH で、読まれた物。中の CATCH が後ろ。
    private readonly List<(bool Number,bool State,bool Message)> handling=[];

    private string ErrorVariable(string name)=>FormattableString.Invariant($"\"@@{name}{this.handling.Count}\"");
    private string ReadError(string field){
        if(this.handling.Count==0){throw new NotSupportedException("CATCH の外の ERROR_NUMBER() などは、Oracle の形で書けません。");}
        var (number,state,message)=this.handling[^1];
        this.handling[^1]=(number||field=="ErrorNumber",state||field=="ErrorState",message||field=="ErrorMessage");
        return this.ErrorVariable(field switch{"ErrorNumber"=>"error","ErrorState"=>"state",_=>"text"});
    }
    // 番号そのものが要る所。決まらなければ、読むときに止める。
    private string ErrorValue(string field)=>this.Support(field=="ErrorMessage"?"known_text":"known_error",this.ReadError(field));
    private static bool IsFilled(NativeExpression expression)=>expression is NativeConstantExpression{Value:string{Length:>0}};
    private static bool IsErrorText(NativeExpression expression)=>expression is NativeLocalExpression local?IsErrorText(local.Expression):expression is NativeSqlOperator{Operator:"ErrorMessage"};
    private static bool IsErrorNumber(NativeExpression expression)=>expression switch{
        NativeSqlOperator{Operator:"ErrorNumber"}=>true,
        NativeSqlConversion{Style:null,Type:"int"} conversion=>IsErrorNumber(conversion.Operand),
        NativeLocalExpression local=>IsErrorNumber(local.Expression),
        _=>false
    };
    // 番号と定数の比較は、番号が1つに決まらなくても、答えの決まることが多い。
    private string? ErrorComparison(string operation,NativeExpression left,NativeExpression right){
        if(!IsErrorNumber(left)||right is not NativeConstantExpression{Value:int number}){return null;}
        if(operation is "=" or "<>"){
            if(undecidedNumbers.Contains(number)){
                throw new NotSupportedException(FormattableString.Invariant($"エラーの番号 {number} は、Oracle では、同じ種類のほかの番号と見分けられないため書けません。"));
            }
        }else if(number<firstUserNumber){return null;}
        return "("+this.ReadError("ErrorNumber")+operation+number.ToString(CultureInfo.InvariantCulture)+")";
    }
    private void Handler(NativeProcedureCatch guarded){
        var start=this.body.Count;
        this.handling.Add(default);
        this.Statements(guarded.Handler);
        var (number,state,message)=this.handling[^1];
        // 補助の関数が断ったエラー、PRINT の文があふれたエラー、短い文字の型に入りきらないエラーは、SQL Server では起きない。受け止めて続けると、違う答えになる。
        var lines=new List<string>{FormattableString.Invariant($"IF SQLCODE IN ({OracleSupport.Refused},{outputFull},{tooLongForText},{tooLongToJoin}) THEN RAISE; END IF;")};
        if(number){this.Remember("error","error_number",this.DuplicateIndexes(guarded.Body),lines);}
        if(state){this.Remember("state","error_state",[],lines);}
        if(message){
            var variable=this.ErrorVariable("text");
            this.Declare(variable+" NVARCHAR2(2000);");
            // SQLERRM は512バイトで切れる。
            lines.Add(variable+":="+this.Support("error_text","SQLCODE","SQLERRM","UTL_CALL_STACK.ERROR_MSG(1)")+";");
            if(!number&&!state){lines.Add("IF "+this.Support("error_number","SQLCODE","SQLERRM")+" IS NULL THEN RAISE; END IF;");}
        }
        this.body.InsertRange(start,lines.Select(line=>this.Spaces(1)+line));
        this.handling.RemoveAt(this.handling.Count-1);
    }
    private void Remember(string name,string function,string[] indexes,List<string> lines){
        var variable=this.ErrorVariable(name);
        this.Declare(variable+" NUMBER(10);");
        lines.Add(variable+":="+this.Support(function,"SQLCODE","SQLERRM")+";");
        // SQL Server に当たる番号の無いエラーは、受け止めずに外へ出す。
        lines.Add("IF "+variable+" IS NULL THEN RAISE; END IF;");
        if(indexes.Length>0){lines.Add("IF SQLCODE=-1 AND ("+string.Join(" OR ",indexes.Select(static index=>"INSTR(SQLERRM,"+TextLiteral(index,false)+")>0"))+") THEN "+variable+":=2601; END IF;");}
    }
    // TRY の中の書き込みで重なりうる、一意の索引。エラーの文には「(スキーマ.名前)」の形で入る。
    private string[] DuplicateIndexes(IReadOnlyList<NativeScalarStatement> tried){
        var reached=this.Reached([..tried]).ToArray();
        var written=reached.Select(static statement=>statement switch{
            NativeProcedureInsertRows insert=>(insert.Schema,insert.Table),
            NativeProcedureUpdate update=>(update.Schema,update.Table),
            NativeProcedureMerge merge=>(merge.Schema,merge.Table),
            _=>(Schema:"",Table:"")
        }).ToHashSet();
        var deleted=reached.Where(static statement=>statement is NativeProcedureDelete||statement is NativeProcedureMerge merge&&merge.Rules.Any(static rule=>rule.Action=="Delete")).ToArray();
        // トリガーは、ほかの表へも書く。消したときに NULL を入れる外部キーも、ほかの表を変える。
        var all=deleted.OfType<NativeProcedureDelete>().Any(delete=>this.Triggered.Contains((delete.Schema,delete.Table)))||written.Any(this.Triggered.Contains)
            ||deleted.Length>0&&source.Catalog?.Schemas.SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.ForeignKeys).Any(static key=>key.DeleteAction is "SET_NULL" or "SET NULL")==true;
        return [..this.UniqueIndexes.Where(index=>all||written.Contains((index.Schema,index.Table))).Select(index=>"("+(owners?.GetValueOrDefault(index.Schema)??index.Schema)+"."+index.Name+")").Distinct().Order(StringComparer.Ordinal)];
    }
}
