using System.Globalization;
using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.Oracle;

/// <summary>1つの表の行を、INSERT の文にする。DB への書き出しと SQL ファイルで、同じ形を使う。</summary>
internal sealed class OracleExportRows{
    // 1つの文に入れる行の数と文字の数。これより多くまとめても速くならなかった。
    private const int maximumRows=100;
    private const int maximumCells=2000;
    private const int maximumLength=1<<16;
    // これより長い値は、CLOB か BLOB の列では、変数につないで渡す。
    private const int pieceLength=500;
    // C# の暦には在って、Oracle の暦には無い日。
    private static readonly (DateTime First,DateTime End) missing=(new(1582,10,5),new(1582,10,15));
    private readonly ExportTable table;
    private readonly ExportColumn[] columns;
    private readonly ColumnCatalog[] definitions;
    private readonly SqlTypeDescriptor[] types;
    private readonly bool[] keys;
    private readonly ComputedDecimalCheck computed;
    private readonly OracleWriter writer;
    private readonly string start;
    private string Name=>this.table.Schema+"."+this.table.Name;
    /// <summary>いちばん先まで進んだ番号。行を書いた後に決まる。</summary>
    internal decimal? LastIdentity{get;private set;}
    /// <summary>空の文字列かバイト列があった列。行を調べた後に決まる。</summary>
    internal HashSet<string> Empties{get;}=new(StringComparer.Ordinal);
    /// <summary>長さの決まっていない列のうち、短い文字の型に入らない値のある列と、その長さ。行を調べた後に決まる。</summary>
    internal Dictionary<string,int> Longest{get;}=new(StringComparer.Ordinal);

    internal OracleExportRows(DatabaseCatalog catalog,ExportTable table,IReadOnlyDictionary<string,string>? owners=null){
        this.table=table;
        var definition=catalog.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
        var source=definition.Columns.ToDictionary(static column=>column.Name,StringComparer.Ordinal);
        var known=new Compilation.NativeTypeSource(catalog,new(catalog.Name,"",[],[]));
        this.computed=new(definition,known.DefaultCollation);
        this.columns=[..table.Columns.Where(column=>source[column.Name].ComputedDefinition is null)];
        this.definitions=[..this.columns.Select(column=>source[column.Name])];
        this.types=[..this.definitions.Select(column=>Compilation.NativeTypeSource.Describe(column.Type,known.DefaultCollation)??throw new NotSupportedException($"{this.Name} — 列 {column.Name}: 型が決まりません。"))];
        this.keys=[..this.columns.Select(column=>known.IsUnique(table.Schema,table.Name,column.Name))];
        this.writer=new(known,owners:owners);
        this.start="INSERT INTO "+this.writer.Relation(table.Schema,table.Name)+" ("+string.Join(this.columns.Length>20?",\n":",",this.columns.Select(column=>this.writer.Quote(column.Name)))+") VALUES";
    }

    // ---- 行を調べる ----
    /// <summary>値を見ないと書けるか決まらない列を全部読み、書けない値の列と理由と行の数を返す。</summary>
    internal IEnumerable<string> Problems(IDisposable read,CancellationToken token){
        var checks=Enumerable.Range(0,this.columns.Length).Where(index=>!(this.types[index].Name is "bit" or "tinyint" or "smallint" or "int" or "bigint" or "real" or "float" or "uniqueidentifier")).ToArray();
        if(checks.Length==0&&this.computed.Inputs.Length==0){yield break;}
        var found=new Dictionary<(int Column,string Reason),long>();
        var changed=new Dictionary<string,long>(StringComparer.Ordinal);
        var inputs=this.computed.Inputs.Select(name=>this.table.Columns.Single(column=>column.Name==name));
        using(var rows=new ExportRowReader(ExportRowReader.Rows(read,this.table.ObjectName),[..checks.Select(index=>this.columns[index]),..inputs],null,this.Name)){
            while(rows.Read()){
                token.ThrowIfCancellationRequested();
                for(var index=0;index<checks.Length;index++){
                    if(this.Inspect(checks[index],rows.GetValue(index)) is{} reason){found[(checks[index],reason)]=found.GetValueOrDefault((checks[index],reason))+1;}
                }
                foreach(var name in this.computed.Problems(rows)){changed[name]=changed.GetValueOrDefault(name)+1;}
            }
        }
        // 長い値のある列は CLOB か BLOB にするので、空の値も入る。
        foreach(var ((column,reason),count) in found.Where(item=>item.Key.Reason!=empty||!this.Longest.ContainsKey(this.columns[item.Key.Column].Name)).OrderBy(static item=>item.Key.Column)){yield return $"列 {this.columns[column].Name}: {reason}({count} 行)";}
        foreach(var (name,count) in changed){yield return $"列 {name}: {ComputedDecimalCheck.Reason}({count} 行)";}
    }
    private const string empty="空の値があります。Oracle では NULL と見分けられません。元の値を直すか、この表を外してください。";
    private string? Inspect(int index,object value){
        var (type,column)=(this.types[index],this.definitions[index]);
        var length=value switch{string text=>text.Length,byte[] bytes=>bytes.Length,_=>-1};
        if(length<0){return Problem(value,type);}
        // 長さの決まった値は、空白か0で埋めて持つ。
        // CLOB と BLOB は、空の値と NULL を見分けられる。
        if(length==0&&type.Name is not("char" or "nchar" or "binary")&&!OracleWriter.IsLarge(type)){
            this.Empties.Add(column.Name);
            if(column.Type.IsNullable){return empty;}
            if(this.keys[index]){return "一意の決まりのある列に、空の値があります。Oracle では NULL になるため、入れられません。";}
        }
        if(Problem(value,type) is{} reason){return reason;}
        // 長さの決まっていない列だけは、長い値の入る型に変えられる。
        if(type.Length is not>0&&!OracleWriter.IsLarge(type)&&(length>OracleWriter.Capacity(type)||type.Name=="varchar"&&Encoding.UTF8.GetByteCount((string)value)>OracleWriter.Capacity(type))){
            this.Longest[column.Name]=Math.Max(this.Longest.GetValueOrDefault(column.Name),Math.Max(length,OracleWriter.Capacity(type)+1));
        }
        return null;
    }
    /// <summary>同じ値で入れられない理由。入れられれば null。</summary>
    private static string? Problem(object value,SqlTypeDescriptor type){
        switch(value){
            case string text:
                if(text.Contains('\0',StringComparison.Ordinal)){return "番号0の文字を含む値があります。";}
                for(var index=0;index<text.Length;index++){
                    if(!char.IsSurrogate(text[index])){continue;}
                    if(!char.IsSurrogatePair(text,index)){return "1文字の途中で切れた文字を含む値があります。";}
                    index++;
                }
                if(type.Length is>0 and var limit&&text.Length>limit){return $"{limit} 文字を超える値があります。";}
                return type.Name=="varchar"&&type.Length is>0&&Encoding.UTF8.GetByteCount(text)>OracleWriter.Capacity(new("varchar",-1))?"バイト数が、Oracle の VARCHAR2 の上限を超える値があります。":null;
            case byte[] bytes:return type.Length is>0 and var size&&bytes.Length>size?$"{size} バイトを超える値があります。":null;
            case decimal number:{
                var (precision,scale)=type.Name switch{"money"=>(19,4),"smallmoney"=>(10,4),_=>(type.Precision??18,(int)(type.Scale??0))};
                if(decimal.Round(number,scale)!=number){return $"小数が {scale} 桁を超える値があります。桁を減らすと値が変わるため、入れられません。";}
                return precision-scale<28&&Math.Abs(decimal.Truncate(number))>=(decimal)Math.Pow(10,precision-scale)?$"整数の部分が {precision-scale} 桁を超える値があります。":null;
            }
            case DateTime moment:{
                if(moment>=missing.First&&moment<missing.End){return "1582年10月5日から14日までの日付があります。Oracle の暦には無い日なので、入れられません。";}
                if(type.Name=="date"){return moment.TimeOfDay==TimeSpan.Zero?null:"日付の列に、時刻のある値があります。";}
                var unit=1L;
                for(var digit=Digits(type);digit<7;digit++){unit*=10;}
                return moment.Ticks%unit==0?null:$"秒の小数が {Digits(type)} 桁を超える値があります。";
            }
            default:return null;
        }
    }
    private static int Digits(SqlTypeDescriptor type)=>type.Name switch{"datetime"=>3,"smalldatetime"=>0,_=>type.Scale??7};

    // ---- 行を書く ----
    /// <summary>行を読み、INSERT の文を1つずつ write へ渡す。</summary>
    /// <returns>渡した行の数。</returns>
    internal async Task<long> WriteAsync(IDisposable read,Func<string,Task> write,IProgress<GeneratedTableLoadProgress>? progress,CancellationToken token){
        using var rows=new ExportRowReader(ExportRowReader.Rows(read,this.table.ObjectName),this.columns,progress,this.Name);
        var statement=new StringBuilder();
        var (count,rising)=(0,this.definitions.FirstOrDefault(static column=>column.IsIdentity)?.IdentityIncrement>0);
        while(rows.Read()){
            token.ThrowIfCancellationRequested();
            var row=new StringBuilder("(");
            var pieces=new StringBuilder();
            var (line,larges)=(1,new List<string>());
            for(var index=0;index<this.columns.Length;index++){
                var value=rows.GetValue(index);
                if(Problem(value,this.types[index]) is{} reason){throw new InvalidDataException($"{this.Name} — 列 {this.columns[index].Name}: {reason}(先頭から {rows.Count} 行目)");}
                if(this.definitions[index].IsIdentity&&value is not DBNull){
                    var number=Convert.ToDecimal(value,CultureInfo.InvariantCulture);
                    if(this.LastIdentity is not{} last||(rising?number>last:number<last)){this.LastIdentity=number;}
                }
                if(index>0){row.Append(',');}
                if(value is string or byte[]&&OracleWriter.IsLarge(this.types[index])&&(value is string text?text.Length:((byte[])value).Length)>pieceLength){
                    // 長い値は、少しずつつないだ変数で渡す。
                    var name=FormattableString.Invariant($"v{index}");
                    larges.Add(name+" "+OracleWriter.Type(this.types[index])+";"+(value is byte[]?"\nh"+name+" CLOB;":""));
                    Pieces(pieces,name,value,SqlTypeRules.IsUnicode(this.types[index]));
                    row.Append(name);
                }else{this.Append(row,ref line,value,index);}
            }
            row.Append(')');
            if(larges.Count>0){
                await Flush().ConfigureAwait(false);
                await write("DECLARE\n"+string.Join("\n",larges)+"\nBEGIN\n"+pieces+this.start+"\n"+row+";\nEND;").ConfigureAwait(false);
                continue;
            }
            statement.Append(count==0?this.start+"\n":",\n").Append(row);
            if(++count==maximumRows||count*this.columns.Length>=maximumCells||statement.Length>=maximumLength){await Flush().ConfigureAwait(false);}
        }
        await Flush().ConfigureAwait(false);
        progress?.Report(new(this.Name,rows.Count,true));
        return rows.Count;

        async Task Flush(){
            if(count==0){return;}
            await write(statement.ToString()).ConfigureAwait(false);
            statement.Clear();
            count=0;
        }
    }
    private void Append(StringBuilder row,ref int line,object value,int index){
        var type=this.types[index];
        var large=OracleWriter.IsLarge(type);
        var parts=value switch{
            DBNull=>["NULL"],
            string{Length:0} or byte[]{Length:0} when large=>[value is string?"EMPTY_CLOB()":"EMPTY_BLOB()"],
            string{Length:0} when type.Name is "char" or "nchar"=>["' '"],
            string text when text.Length>0=>[..OracleWriter.Pieces(text,SqlTypeRules.IsUnicode(type))],
            byte[]{Length:>0} bytes=>Bytes(type is{Name:"binary",Length:{} size}&&bytes.Length<size?[..bytes,..new byte[size-bytes.Length]]:bytes),
            string or byte[]=>["NULL"],
            Guid id=>["HEXTORAW('"+id.ToString("N")+"')"],
            DateTime day when type.Name=="date"=>["DATE '"+day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+"'"],
            DateTime moment=>["TIMESTAMP '"+moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF",CultureInfo.InvariantCulture)+"'"],
            _=>(string[])[this.writer.Literal(value)]
        };
        // 1つの文の中の行は、同じ列の型をそろえる。
        var close=large&&(value is string{Length:>0}||value is byte[]{Length:>0});
        if(close){
            var open=value is byte[]?"TO_BLOB(":SqlTypeRules.IsUnicode(type)?"TO_NCLOB(":"TO_CLOB(";
            row.Append(open);
            line+=open.Length;
        }
        for(var part=0;part<parts.Length;part++){
            if(part>0){row.Append("||");}
            if(line>0&&line+parts[part].Length>1000){
                row.Append('\n');
                line=0;
            }
            row.Append(parts[part]);
            line+=parts[part].Length+2;
        }
        if(close){row.Append(')');}
    }
    private static string[] Bytes(byte[] value)=>value.Length<=pieceLength?["HEXTORAW('"+Convert.ToHexString(value)+"')"]
        :["UTL_RAW.CONCAT("+string.Join(",\n",value.Chunk(pieceLength).Select(static part=>"HEXTORAW('"+Convert.ToHexString(part)+"')"))+")"];
    private static void Pieces(StringBuilder text,string name,object value,bool national){
        if(value is string characters){
            foreach(var piece in OracleWriter.Pieces(characters,national)){text.Append(name).Append(":=").Append(name).Append("||").Append(piece).Append(";\n");}
            return;
        }
        // 16進の文字を先につなぎ、まとめてバイト列に直す。少しずつ直すと、10倍以上遅い。
        foreach(var part in ((byte[])value).Chunk(pieceLength)){text.Append(CultureInfo.InvariantCulture,$"h{name}:=h{name}||'{Convert.ToHexString(part)}';\n");}
        text.Append(CultureInfo.InvariantCulture,$"DBMS_LOB.CREATETEMPORARY({name},TRUE);\nFOR i IN 0..CEIL(DBMS_LOB.GETLENGTH(h{name})/16000)-1 LOOP DBMS_LOB.APPEND({name},TO_BLOB(HEXTORAW(DBMS_LOB.SUBSTR(h{name},16000,i*16000+1)))); END LOOP;\n");
    }
}
