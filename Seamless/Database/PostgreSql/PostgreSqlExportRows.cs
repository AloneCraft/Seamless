using System.Globalization;
using System.Numerics;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.PostgreSql;

/// <summary>1つの表の行を、COPY の文字の形にする。DB への書き出しと SQL ファイルで、同じ形を使う。</summary>
internal sealed class PostgreSqlExportRows{
    // この長さまで溜めてから渡す。
    private const int blockLength=1<<16;
    private readonly ExportTable table;
    private readonly ExportColumn[] columns;
    private readonly SqlTypeDescriptor[] types;
    // 型だけでは、入るかどうかが決まらない列。
    private readonly bool[] uncertain;
    // 答えの小数が、列の型に入りきらないことのある計算列。
    private readonly (string Name,SqlServerConstraintExpression Value,int Scale)[] reduced;
    private string Name=>this.table.Schema+"."+this.table.Name;
    /// <summary>行を受け取る文。</summary>
    internal string Copy{get;}

    internal PostgreSqlExportRows(DatabaseCatalog catalog,ExportTable table){
        this.table=table;
        var collation=catalog.DefaultCollation??NativeTypeSource.BaseCollation;
        var definition=catalog.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
        var source=definition.Columns.ToDictionary(static column=>column.Name,StringComparer.Ordinal);
        this.reduced=[..from column in definition.Columns where column.ComputedDefinition is not null let type=NativeTypeSource.Describe(column.Type,collation)
            where type is not null&&PostgreSqlSchemaScript.Reduced(column,definition,type) is not null select (column.Name,column.ComputedExpression!,(int)type.Scale!.Value)];
        // 計算列の値は、PostgreSQL が作る。
        this.columns=[..table.Columns.Where(column=>source[column.Name].ComputedDefinition is null)];
        this.types=[..this.columns.Select(column=>NativeTypeSource.Describe(source[column.Name].Type,collation)??throw new NotSupportedException($"{this.Name} — 列 {column.Name}: 型が決まりません。"))];
        this.uncertain=[..this.columns.Select((column,index)=>this.types[index] is{Name:"xml"} or{Name:"datetime2" or "time",Scale:null or>6}
            ||this.types[index].Name is "decimal" or "money" or "smallmoney"&&source[column.Name].Type.RuntimeType is null)];
        var writer=new PostgreSqlWriter(new(catalog,new(catalog.Name,"",[],[])));
        this.Copy="COPY "+writer.Relation(table.Schema,table.Name)+" ("+string.Join(",",this.columns.Select(column=>writer.Quote(column.Name)))+") FROM STDIN";
    }

    /// <summary>行を読み、write へ少しずつ渡す。同じ値で入れられない値があれば、その場で止める。</summary>
    /// <returns>渡した行の数。</returns>
    internal async Task<long> WriteAsync(IDisposable read,Func<ReadOnlyMemory<char>,Task> write,IProgress<GeneratedTableLoadProgress>? progress,CancellationToken token){
        using var rows=new ExportRowReader(ExportRowReader.Rows(read,this.table.ObjectName),this.columns,progress,this.Name);
        var text=new StringBuilder();
        while(rows.Read()){
            token.ThrowIfCancellationRequested();
            for(var index=0;index<this.columns.Length;index++){
                if(index>0){text.Append('\t');}
                if(Append(text,rows.GetValue(index),this.types[index]) is{} reason){throw new InvalidDataException($"{this.Name} — 列 {this.columns[index].Name}: {reason}(先頭から {rows.Count} 行目)");}
            }
            foreach(var (name,value,scale) in this.reduced){
                if(Changes(value,scale,rows) is{} reason){throw new InvalidDataException($"{this.Name} — 列 {name}: {reason}(先頭から {rows.Count} 行目)");}
            }
            text.Append('\n');
            if(text.Length>=blockLength){await Flush().ConfigureAwait(false);}
        }
        if(text.Length>0){await Flush().ConfigureAwait(false);}
        progress?.Report(new(this.Name,rows.Count,true));
        return rows.Count;

        async Task Flush(){
            await write(text.ToString().AsMemory()).ConfigureAwait(false);
            text.Clear();
        }
    }
    /// <summary>型だけでは決まらない列を全部読み、入れられない値の列と行の数を返す。</summary>
    /// <param name="keys">型の上で、索引に入りきらないことのあるキー。</param>
    internal IEnumerable<string> Problems(IDisposable read,IReadOnlyList<(string Name,string[] Columns)> keys,CancellationToken token){
        var checks=Enumerable.Range(0,this.columns.Length).Where(index=>this.uncertain[index]).ToArray();
        if(checks.Length==0&&keys.Count==0&&this.reduced.Length==0){yield break;}
        var found=new Dictionary<(int Column,string Reason),long>();
        var changed=new Dictionary<(string Column,string Reason),long>();
        var inputs=this.reduced.SelectMany(static item=>Inputs(item.Value)).Distinct(StringComparer.Ordinal).Select(name=>this.table.Columns.Single(column=>column.Name==name)).ToArray();
        var measured=keys.SelectMany(static key=>key.Columns).Distinct(StringComparer.Ordinal).Select(name=>this.table.Columns.Single(column=>column.Name==name)).ToArray();
        var places=keys.Select(key=>key.Columns.Select(name=>checks.Length+Array.FindIndex(measured,column=>column.Name==name)).ToArray()).ToArray();
        var large=new long[keys.Count];
        using(var rows=new ExportRowReader(ExportRowReader.Rows(read,this.table.ObjectName),[..checks.Select(index=>this.columns[index]),..measured,..inputs],null,this.Name)){
            var text=new StringBuilder();
            while(rows.Read()){
                token.ThrowIfCancellationRequested();
                for(var index=0;index<checks.Length;index++){
                    text.Clear();
                    if(Append(text,rows.GetValue(index),this.types[checks[index]]) is{} reason){found[(checks[index],reason)]=found.GetValueOrDefault((checks[index],reason))+1;}
                }
                foreach(var (name,value,scale) in this.reduced){
                    if(Changes(value,scale,rows) is{} reason){changed[(name,reason)]=changed.GetValueOrDefault((name,reason))+1;}
                }
                for(var index=0;index<places.Length;index++){
                    if(PostgreSqlSchemaScript.EntryHeader+places[index].Sum(place=>(long)EntrySize(rows.GetValue(place)))>PostgreSqlSchemaScript.EntryLimit){large[index]++;}
                }
            }
        }
        foreach(var ((column,reason),count) in found.OrderBy(static item=>item.Key.Column)){yield return $"列 {this.columns[column].Name}: {reason}({count} 行)";}
        foreach(var ((name,reason),count) in changed){yield return $"列 {name}: {reason}({count} 行)";}
        for(var index=0;index<large.Length;index++){
            if(large[index]>0){yield return $"{keys[index].Name}: 値が長すぎて、PostgreSQL の索引に入らないことがあります。索引の1件は {PostgreSqlSchemaScript.EntryLimit} バイトまでです({large[index]} 行)。";}
        }
    }
    private static int EntrySize(object value)=>value switch{
        string text=>PostgreSqlSchemaScript.EntrySize(Encoding.UTF8.GetByteCount(text)),
        byte[] bytes=>PostgreSqlSchemaScript.EntrySize(bytes.Length),
        DBNull=>0,
        _=>32
    };

    /// <summary>答えを、行の値から桁を落とさずに求められる式か。</summary>
    internal static bool CanCalculate(SqlServerConstraintExpression value)=>value.Operation switch{
        SqlConstraintOperation.Column=>true,
        SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply or SqlConstraintOperation.ReplaceNull=>CanCalculate(value.Left!)&&CanCalculate(value.Right!),
        _=>value.TryExactDecimal(out _)
    };
    private static IEnumerable<string> Inputs(SqlServerConstraintExpression value)=>value.Operation==SqlConstraintOperation.Column?[value.Column!]:
        new[]{value.Left,value.Right}.OfType<SqlServerConstraintExpression>().SelectMany(Inputs);
    // 計算列の答えが、列の型に入れると変わるか。C# の答えは28桁ほどで丸まるので、丸めずに計算して比べる。
    private static string? Changes(SqlServerConstraintExpression rule,int scale,ExportRowReader row){
        var fits=true;
        var answer=Calculate(rule);
        return !fits?"計算列の答えが C# の decimal の桁に収まらない行があります。PostgreSQL の答えと同じになりません。":
            answer?.Scale>scale?$"計算列の答えの小数が {scale} 桁を超える行があります。桁を減らすと値が変わるため、書き出せません。":null;

        // 値は Number÷10^Scale。後ろの0は落とす。
        (BigInteger Number,int Scale)? Calculate(SqlServerConstraintExpression value){
            if(value.TryExactDecimal(out var constant)){return Parts(constant);}
            switch(value.Operation){
                case SqlConstraintOperation.Column:return row[value.Column!] is DBNull?null:Parts(Convert.ToDecimal(row[value.Column!],CultureInfo.InvariantCulture));
                case SqlConstraintOperation.ReplaceNull:return Calculate(value.Left!)??Calculate(value.Right!);
            }
            if(Calculate(value.Left!) is not{} left||Calculate(value.Right!) is not{} right){return null;}
            if(value.Operation==SqlConstraintOperation.Multiply){return Kept(left.Number*right.Number,left.Scale+right.Scale);}
            var digits=Math.Max(left.Scale,right.Scale);
            var (a,b)=(left.Number*BigInteger.Pow(10,digits-left.Scale),right.Number*BigInteger.Pow(10,digits-right.Scale));
            return Kept(value.Operation==SqlConstraintOperation.Add?a+b:a-b,digits);
        }
        (BigInteger Number,int Scale) Kept(BigInteger number,int digits){
            var result=Trimmed(number,digits);
            fits&=result.Scale<=28&&BigInteger.Abs(result.Number)<=new BigInteger(decimal.MaxValue);
            return result;
        }
    }
    private static (BigInteger Number,int Scale) Parts(decimal value){
        var bits=decimal.GetBits(value);
        var number=((BigInteger)(uint)bits[2]<<64)|((BigInteger)(uint)bits[1]<<32)|(uint)bits[0];
        return Trimmed(value<0?-number:number,value.Scale);
    }
    private static (BigInteger Number,int Scale) Trimmed(BigInteger number,int scale){
        for(;scale>0&&number%10==0;scale--){number/=10;}
        return(number,scale);
    }

    /// <summary>1つの値を COPY の文字にする。同じ値で入れられなければ、理由を返す。</summary>
    internal static string? Append(StringBuilder text,object value,SqlTypeDescriptor type){
        switch(value){
            case DBNull:
                text.Append("\\N");
                return null;
            case bool flag:
                text.Append(flag?'t':'f');
                return null;
            case byte or short or int or long:
                text.Append(CultureInfo.InvariantCulture,$"{value}");
                return null;
            case decimal number:{
                var (precision,scale)=type.Name switch{"money"=>(19,4),"smallmoney"=>(10,4),"decimal"=>(type.Precision??18,(int)(type.Scale??0)),_=>(38,28)};
                if(decimal.Round(number,scale)!=number){return $"小数が {scale} 桁を超える値があります。桁を減らすと値が変わるため、入れられません。";}
                if(precision-scale<28&&Math.Abs(decimal.Truncate(number))>=Power(precision-scale)){return $"整数の部分が {precision-scale} 桁を超える値があります。";}
                text.Append(CultureInfo.InvariantCulture,$"{number}");
                return null;
            }
            case float number:
                text.Append(number.ToString("R",CultureInfo.InvariantCulture));
                return null;
            case double number:
                text.Append(number.ToString("R",CultureInfo.InvariantCulture));
                return null;
            case Guid id:
                text.Append(id.ToString("D"));
                return null;
            case DateTime moment:{
                if(type.Name=="date"){
                    text.Append(moment.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
                    return moment.TimeOfDay==TimeSpan.Zero?null:"日付の列に、時刻のある値があります。";
                }
                text.Append(moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture));
                return Fraction(moment.Ticks,type);
            }
            case TimeSpan time:
                text.Append(time.ToString(@"hh\:mm\:ss\.ffffff",CultureInfo.InvariantCulture));
                return time<TimeSpan.Zero||time>=TimeSpan.FromDays(1)?"1日の時刻でない値があります。":Fraction(time.Ticks,type);
            // PostgreSQL は、xml を読むときに、先頭の宣言か改行1つを落とす。ほかは、入れた文字のまま返す。
            case string characters when type.Name=="xml"&&(characters.StartsWith('\n')||characters.StartsWith("<?xml",StringComparison.Ordinal)&&characters.Length>5&&char.IsWhiteSpace(characters[5])):
                return "xml の宣言か改行で始まる値があります。PostgreSQL は、読むときに先頭を落とします。";
            case string characters:return AppendText(text,characters,type);
            case byte[] bytes:
                if(type.Length is>0 and var limit&&bytes.Length>limit){return $"{limit} バイトを超える値があります。";}
                text.Append("\\\\x").Append(Convert.ToHexString(bytes));
                // 長さの決まったバイト列は、SQL Server と同じく、足りない分を0で埋める。
                if(type is{Name:"binary",Length:>0}){text.Append('0',(type.Length.Value-bytes.Length)*2);}
                return null;
            default:return "この型の値は書けません。 "+value.GetType().Name;
        }
    }
    private static decimal Power(int digits){
        var result=1m;
        for(;digits>0;digits--){result*=10;}
        return result;
    }
    private static string? Fraction(long ticks,SqlTypeDescriptor type){
        var digits=PostgreSqlWriter.TimeDigits(type);
        var unit=1L;
        for(var digit=digits;digit<7;digit++){unit*=10;}
        return ticks%unit==0?null:digits==6?"秒の小数の7桁目が0でない値があります。PostgreSQL は6桁までなので、同じ値で入れられません。":$"秒の小数が {digits} 桁を超える値があります。";
    }
    private static string? AppendText(StringBuilder text,string characters,SqlTypeDescriptor type){
        var count=0;
        for(var index=0;index<characters.Length;index++,count++){
            var character=characters[index];
            switch(character){
                case '\0':return "番号0の文字を含む値があります。PostgreSQL の文字には入れられません。";
                case '\\':text.Append("\\\\");break;
                case '\t':text.Append("\\t");break;
                case '\n':text.Append("\\n");break;
                case '\r':text.Append("\\r");break;
                default:
                    if(char.IsSurrogate(character)){
                        if(!char.IsSurrogatePair(characters,index)){return "1文字の途中で切れた文字を含む値があります。PostgreSQL の文字には入れられません。";}
                        text.Append(character);
                        character=characters[++index];
                    }
                    text.Append(character);
                    break;
            }
        }
        // PostgreSQL は、はみ出すのが後ろの空白だけなら、黙って切る。
        return type.Length is>0 and var limit&&count>limit?$"{limit} 文字を超える値があります。":null;
    }
}
