using System.Data.Common;
using System.Globalization;
using System.Text;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

/// <summary>書き出す列。Name は MySQL の書き方の名前。</summary>
internal sealed record MySqlRowColumn(string Name,string Text,SqlTypeDescriptor Type);

/// <summary>
/// 行を入れる文を作る。値は文の中に書くので、引数の型や丸め方、つなぐ部品の設定で変わらない。
/// MySQL が黙って変える値(日時の7桁目、桁の多い小数など)は、入れる前に理由を付けて断る。
/// </summary>
internal sealed class MySqlRowWriter(string table,IReadOnlyList<MySqlRowColumn> columns){
    // 1つの文の、めやすの長さ(バイト)。
    private const int batchBytes=1<<20;
    private static readonly MySqlWriter writer=new();
    internal string Table=>table;
    internal IReadOnlySet<string> Names{get;}=columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
    private string Head{get;}="INSERT INTO "+table+" ("+string.Join(",",columns.Select(static column=>column.Text))+") VALUES ";

    /// <summary>行を、まとめて入れる文にする。</summary>
    /// <param name="maximumBytes">1つの文の長さの上限。超える行は断る。</param>
    internal IEnumerable<string> Statements(DbDataReader rows,long maximumBytes){
        var batch=new StringBuilder();
        var (size,number)=(0L,0L);
        var head=Encoding.UTF8.GetByteCount(this.Head);
        while(rows.Read()){
            number++;
            var row=new StringBuilder("(");
            for(var index=0;index<columns.Count;index++){
                if(index>0){row.Append(',');}
                try{row.Append(Value(rows.GetValue(index),columns[index].Type));}
                catch(NotSupportedException error){throw new InvalidDataException($"表 {table} の {number} 行目の列 {columns[index].Name} を書けません。 {error.Message}",error);}
            }
            var text=row.Append(')').ToString();
            var length=Encoding.UTF8.GetByteCount(text)+1L;
            if(head+length>maximumBytes){throw new InvalidDataException($"表 {table} の {number} 行目は、MySQL が1つの文で受け取れる長さ({maximumBytes} バイト)を超えます。max_allowed_packet を大きくしてください。");}
            if(batch.Length>0&&head+size+length>Math.Min(batchBytes,maximumBytes)){
                yield return this.Head+batch;
                batch.Clear();
                size=0;
            }
            if(batch.Length>0){batch.Append(',');}
            batch.Append(text);
            size+=length;
        }
        if(batch.Length>0){yield return this.Head+batch;}
    }

    /// <summary>そのまま入らない値を、列ごとに数える。</summary>
    internal IEnumerable<string> Problems(DbDataReader rows,CancellationToken token){
        var problems=new (string Reason,long Count)?[columns.Count];
        while(rows.Read()){
            token.ThrowIfCancellationRequested();
            for(var index=0;index<columns.Count;index++){
                if(Problem(rows.GetValue(index),columns[index].Type) is{} reason){problems[index]=(problems[index]?.Reason??reason,(problems[index]?.Count??0)+1);}
            }
        }
        return columns.Zip(problems).Where(static pair=>pair.Second is not null).Select(static pair=>$"列 {pair.First.Name} — {pair.Second!.Value.Reason} {pair.Second!.Value.Count} 行");
    }

    /// <summary>1つの値を、列の型の書き方にする。</summary>
    internal static string Value(object value,SqlTypeDescriptor type)=>Problem(value,type) is{} reason?throw new NotSupportedException(reason):value switch{
        DBNull=>"NULL",
        Guid guid=>writer.Literal(guid.ToByteArray()),
        DateTime moment=>type.Name=="date"?Quoted(moment.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)):Quoted(moment.ToString("yyyy-MM-dd HH:mm:ss.ffffff",CultureInfo.InvariantCulture)),
        // 元の時差は残らない。同じ瞬間の、世界標準時の日時にする。
        DateTimeOffset moment=>Quoted(moment.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff",CultureInfo.InvariantCulture)),
        TimeSpan time=>Quoted(time.ToString(@"hh\:mm\:ss\.ffffff",CultureInfo.InvariantCulture)),
        _=>writer.Literal(value)
    };
    private static string Quoted(string text)=>"'"+text+"'";

    // 値を変えないと入らない理由。入るなら null。桁のあふれと長すぎるバイト列は、MySQL がエラーにする。
    private static string? Problem(object value,SqlTypeDescriptor type){
        switch(value){
            case string text:{
                var letters=0;
                for(var index=0;index<text.Length;index++,letters++){
                    if(!char.IsSurrogate(text[index])){continue;}
                    if(!char.IsSurrogatePair(text,index)){return "1文字の途中で切れた文字があります。";}
                    index++;
                }
                // 後ろの空白だけが余る文字は、MySQL がエラーにしないで切る。
                return type.Length>0&&letters>type.Length?"列の長さを超える文字があります。":null;
            }
            case float number:return float.IsFinite(number)?null:"無限大や、数でない値があります。";
            case double number:return double.IsFinite(number)?null:"無限大や、数でない値があります。";
            case decimal number:{
                var scale=type.Name is "money" or "smallmoney"?4:SqlTypeRules.IsInteger(type)?0:type.Scale??0;
                return scale>=28||decimal.Round(number,scale)==number?null:"列より細かい小数があります。";
            }
            case DateTime moment when type.Name=="date":return moment.TimeOfDay==TimeSpan.Zero?null:"日付の列に、時刻があります。";
            case DateTime moment:return Fits(moment.Ticks,type)?null:"日時の小数が、MySQL の列に入る桁より細かい値があります。";
            case DateTimeOffset moment:return Fits(moment.Ticks,type)?null:"日時の小数が、MySQL の列に入る桁より細かい値があります。";
            case TimeSpan time:return Fits(time.Ticks,type)?null:"時刻の小数が、MySQL の列に入る桁より細かい値があります。";
            case DBNull or bool or byte or sbyte or short or ushort or int or uint or long or ulong or Guid or byte[]:return null;
            default:return "MySQL の形で書けない値です。 "+value.GetType();
        }
    }
    private static bool Fits(long ticks,SqlTypeDescriptor type){
        var digits=type.Name switch{"smalldatetime"=>0,"datetime"=>3,_=>Math.Min(type.Scale??7,(byte)6)};
        var step=TimeSpan.TicksPerSecond;
        for(var index=0;index<digits;index++){step/=10;}
        return ticks%step==0;
    }
}
