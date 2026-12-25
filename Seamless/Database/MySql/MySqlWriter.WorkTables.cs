using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

// 手続きの中だけの表と、行を1行ずつ読むカーソルと、自分自身を使う WITH を書く。
internal sealed partial class MySqlWriter{
    // 前の段の行を読む表の代わりの名前。
    private const string recursion="@@recursion";
    // 書いている手続きの名前。一時表は接続に1つなので、ほかの手続きの物と分ける。
    private string procedure="";
    // 表ごとに、1つの文で同時に読む数。
    private readonly Dictionary<string,int> reads=new(StringComparer.Ordinal);
    // 書き換える文が読む、表とビューの写し。写しの名前ごとに、作る文を持つ。
    private readonly Dictionary<string,string> mirrors=new(StringComparer.Ordinal);
    // 開いているカーソルの、番号と、読む値の型。
    private readonly Dictionary<string,(int Number,SqlTypeDescriptor[] Types)> cursors=new(StringComparer.Ordinal);
    // 直前の繰り返しが、行を最後まで読んだときにだけ終わるか。
    private bool readsAll;

    // ---- 手続きの中だけの表 ----
    private void BeginWorkTables(string name){
        this.procedure=name;
        this.reads.Clear();
        this.mirrors.Clear();
        this.cursors.Clear();
    }
    // copy が2からの物は、同じ文でもう一度読むための写し。
    private string WorkRelation(string name,int copy=1){
        var full=this.procedure+name+(copy==1?"":" "+copy.ToString(CultureInfo.InvariantCulture));
        // 同じ名前の一時表があると、本物の表が見えなくなる。
        if(this.source.Table("dbo",full) is not null){throw new NotSupportedException("手続きの中だけの表と同じ名前の表があるため、MySQL では区別できません。 "+full);}
        return full.Length>64?throw new NotSupportedException("手続きの名前と、手続きの中だけの表の名前を合わせると、MySQL の名前の上限の 64 文字を超えます。 "+full):this.Quote(full);
    }
    /// <summary>
    /// MySQL は、1つの文の中で同じ一時表を2回使えない。2つ目からは、写しを読む形にする。
    /// 書き込む文では、書き込む表が先に来るので、読むのは書く前の行の写しになる。
    /// </summary>
    private (string Text,IReadOnlyList<(string Name,int Copy)> Copies) Separate(string text){
        if(this.source.WorkTables.IsEmpty||!text.Contains('`',StringComparison.Ordinal)){return(text,[]);}
        var tables=this.source.WorkTables.ToDictionary(table=>this.WorkRelation(table.Name),static table=>table.Name,StringComparer.Ordinal);
        var used=new Dictionary<string,int>(StringComparer.Ordinal);
        var (result,copies)=(new StringBuilder(),new List<(string,int)>());
        foreach(var (_,piece) in Pieces(text)){
            var part=piece;
            if(tables.TryGetValue(part,out var name)){
                var count=used[name]=used.GetValueOrDefault(name)+1;
                if(count>1){
                    copies.Add((name,count));
                    this.reads[name]=Math.Max(count,this.reads.GetValueOrDefault(name));
                    part=this.WorkRelation(name,count);
                }
            }
            result.Append(part);
        }
        return(result.ToString(),copies);
    }
    // 囲んだ名前と文字を1つにまとめ、ほかは1文字ずつ返す。
    private static IEnumerable<(int Start,string Text)> Pieces(string text){
        for(var index=0;index<text.Length;){
            var start=index++;
            if(text[start] is '\'' or '`'){
                // 2つ続けた囲み文字は、中の1文字。
                while(text[index]!=text[start]||index+1<text.Length&&text[index+1]==text[start]){index+=text[index]==text[start]?2:1;}
                index++;
            }
            yield return(start,text[start..index]);
        }
    }
    private void Refresh(IReadOnlyList<(string Name,int Copy)> copies){
        foreach(var (name,copy) in copies){this.Refill(this.WorkRelation(name,copy),this.WorkRelation(name));}
    }
    private void Refill(string copy,string relation){
        this.body.Add(new string(' ',this.indent*4)+"DELETE FROM "+copy+";");
        this.body.Add(new string(' ',this.indent*4)+"INSERT INTO "+copy+" SELECT * FROM "+relation+";");
    }

    // ---- 書き換える表の写し ----
    private IEnumerable<string> Views()=>(this.source.Catalog?.Schemas??[]).SelectMany(schema=>schema.Views.Select(view=>this.Relation(schema.Name,view.Name)));
    /// <summary>
    /// MySQL は、UPDATE と DELETE が書き換える表と、その表を読むビューを、同じ文の副問い合わせで読めない。文の前に作った写しを読む形にする。
    /// 副問い合わせの中で写す形(派生表)は使えない。初めて読む時に写すので、前の行を書き換えた後の値が混ざる。
    /// ビューは、読む表が目録では分からないので、いつも写す。
    /// </summary>
    private string Mirror(string schema,string table,string text,List<(string Copy,string Relation)> copies){
        // 手続きの中だけの表は、Separate が写しに置き換える。
        if(schema.Length==0){return text;}
        var target=this.Relation(schema,table);
        HashSet<string> relations=[target,..this.Views()];
        var result=new StringBuilder();
        foreach(var (start,part) in Pieces(text)){
            if(relations.Contains(part)&&Regex.IsMatch(text[..start],@"\b(?:FROM|JOIN)[ (]+\z",RegexOptions.CultureInvariant|RegexOptions.RightToLeft)){
                var copy=this.WorkRelation(" "+part[1..^1].Replace("``","`",StringComparison.Ordinal),copies.Count(item=>item.Relation==part)+2);
                copies.Add((copy,part));
                string[] key=part==target?[..this.Table(schema,table).PrimaryKey]:[];
                this.mirrors[copy]="CREATE TEMPORARY TABLE "+copy+(key.Length==0?"":" (PRIMARY KEY ("+this.ColumnList(key)+"))")+" AS SELECT * FROM "+part+" LIMIT 0;";
                result.Append(copy);
            }else{result.Append(part);}
        }
        return result.ToString();
    }
    private void Refill(List<(string Copy,string Relation)> copies){foreach(var (copy,relation) in copies){this.Refill(copy,relation);}}
    // 関数は1行ごとに動き、もう書き換えた行を読む。SQL Server は、書き換える前の行を読む。
    private void RefuseFunctionRead(string schema,string table){
        if(schema.Length==0){return;}
        string[] relations=[this.Relation(schema,table),..this.Views()];
        var visited=new HashSet<(string,string)>();
        foreach(var name in this.called){Check(name);}

        void Check((string Schema,string Name) name){
            if(!visited.Add(name)){return;}
            var writer=new MySqlWriter(this.source);
            var text=string.Concat(writer.Scalar(this.source.Function(name.Schema,name.Name)!));
            if(relations.Any(relation=>Reads(relation,text))){
                throw new NotSupportedException("書き込む表かビューを読む関数を、同じ文の中で呼ぶ手続きは、MySQL では書き換えた後の行を読んでしまうため書けません。 "+name.Schema+"."+name.Name);
            }
            foreach(var inner in writer.called){Check(inner);}
        }
    }
    // SQL Server では1回の呼び出しの中だけの表。初めに全部作り、終わる所で消す。
    private (IReadOnlyList<string> Create,string Drop) CreateWorkTables(){
        var (create,names)=(new List<string>(),new List<string>());
        foreach(var table in this.source.WorkTables){
            string[] relations=[..Enumerable.Range(1,Math.Max(1,this.reads.GetValueOrDefault(table.Name))).Select(copy=>this.WorkRelation(table.Name,copy))];
            this.TableRow("",table.Name,[..table.Broken]);
            var added=this.guards=[];
            try{
                string[] checks=[..table.Broken.Select(broken=>"NOT "+this.Expression(broken))];
                if(added.Count!=0||checks.Any(static check=>check.Contains(MySqlSupport.Prefix,StringComparison.Ordinal))){
                    throw new NotSupportedException("手続きの中だけの表の検査に、MySQL の表には書けない式があります。 "+table.Name);
                }
                create.AddRange(MySqlSchemaScript.WorkTable(this,this.source,table,relations,checks));
            }finally{this.guards=null;}
            names.AddRange(relations);
        }
        foreach(var (copy,text) in this.mirrors){
            create.Add(text);
            names.Add(copy);
        }
        return(create,"DROP TEMPORARY TABLE IF EXISTS "+string.Join(",",names)+";");
    }

    // ---- カーソル ----
    private static string Cursor(int number)=>FormattableString.Invariant($"`@@cursor{number}`");
    private static string CursorEnd(int number)=>FormattableString.Invariant($"`@@end{number}`");
    private static string CursorValue(int number,int index)=>FormattableString.Invariant($"`@@cursor{number}_{index+1}`");
    private void OpenCursor(NativeProcedureCursorOpen open){
        open=open with{Rows=this.Limited(open.Rows)};
        this.types.Rows(open.Rows.Source,open.Rows.Items);
        SqlTypeDescriptor[] types=[..open.Rows.Items.Take(open.Columns).Select(this.types.Get)];
        var (select,copies)=this.Separate(this.RowsSql(open.Rows,types,[..types.Select(static _=>"")],(expression,text,_)=>this.Item(expression,text)));
        this.Refresh(copies);
        var number=++this.blocks;
        this.cursors[open.Name]=(number,types);
        // MySQL のカーソルは、開いた時の行を読む。後の書き込みは見えない。
        this.Line("BEGIN");
        this.indent++;
        this.Line("DECLARE "+CursorEnd(number)+" int DEFAULT 0;");
        for(var index=0;index<types.Length;index++){this.Line("DECLARE "+CursorValue(number,index)+" "+Type(types[index])+";");}
        this.Lines("DECLARE "+Cursor(number)+" CURSOR FOR "+select+";","OPEN "+Cursor(number)+";");
    }
    private void FetchCursor(NativeProcedureCursorFetch fetch){
        var (number,types)=this.cursors[fetch.Name];
        // 行が無ければ、変数は前の行の値のまま残る。印は、この読み取りだけで付ける。ほかの文の、行が無いという知らせと混ざらない。
        this.Lines("BEGIN","    DECLARE CONTINUE HANDLER FOR NOT FOUND SET "+CursorEnd(number)+"=1;",
            "    FETCH "+Cursor(number)+" INTO "+string.Join(",",types.Select((_,index)=>CursorValue(number,index)))+";","END;",
            "IF "+CursorEnd(number)+"=1 THEN LEAVE "+this.loops[^1]+"; END IF;");
        for(var index=0;index<fetch.Targets.Length;index++){
            var value=CursorValue(number,index);
            var target=this.types.Variables[fetch.Targets[index]];
            this.Line("SET "+this.Parameter(fetch.Targets[index])+"="+this.ConvertValue(this.types.Add(new NativeColumnExpression(value),types[index]),value,types[index],target)+";");
        }
    }
    private Action? CloseCursor(string name){
        this.Line("CLOSE "+Cursor(this.cursors[name].Number)+";");
        this.indent--;
        this.Line("END;");
        // 閉じても @@ROWCOUNT は変わらない。最後の、行の無い読み取りの 0 が残る。
        var (end,spaces)=(this.body.Count,new string(' ',this.indent*4));
        return this.readsAll?this.After(()=>this.body.Insert(end,spaces+"SET "+rowCount+"=0;")):null;
    }
    private static bool Breaks(ImmutableArray<NativeScalarStatement> statements)=>statements.Any(static statement=>statement switch{
        NativeProcedureLoopExit exit=>!exit.Continues,
        NativeScalarIf branch=>Breaks(branch.WhenTrue)||Breaks(branch.WhenFalse),
        NativeProcedureCatch guarded=>Breaks(guarded.Body)||Breaks(guarded.Handler),
        _=>false
    });

    // ---- 自分自身を使う WITH ----
    // MySQL の数え方では、行の増えない最後の1段も1回になる。SQL Server の 0 は、上限が無いこと。
    private static string RecursionLimit(NativeRecursiveCte cte)=>FormattableString.Invariant($"/*+ SET_VAR(cte_max_recursion_depth={(cte.MaxRecursion==0?uint.MaxValue:cte.MaxRecursion+1L)}) */ ");
    private string Recursion(NativeRecursiveCte cte){
        var first=this.types.After(cte.Anchor);
        SqlTypeDescriptor[] kinds=[..cte.Columns.Select(name=>first.GetValueOrDefault(name)??throw new NotSupportedException("再帰の問い合わせの列の型が決まりません。 "+name))];
        // 前の段の行は、普通の表と同じ平らな形で読む。MySQL は、副問い合わせの中では読めない。
        var enclosing=this.source.WorkTables;
        this.source.WorkTables=enclosing.Add(new(recursion,[..cte.Columns.Select((name,index)=>new NativeProcedureWorkColumn(name,kinds[index].ToString(),true,kinds[index].Collation))],[],[]));
        string step;
        try{
            var previous=new NativeTable("",recursion,recursion,[..cte.Columns.Select(static name=>new NativeColumn(name,"System.Object",true))],[]);
            var query=Read(cte.Step);
            this.types.Query(query);
            var next=this.types.After(query);
            for(var index=0;index<kinds.Length;index++){
                // SQL Server は、始まりの行と次の段の行とで、列の型が同じでなければ作れない。
                if(next.GetValueOrDefault(cte.Columns[index]) is not{} type||Type(type)!=Type(kinds[index])){
                    throw new NotSupportedException("再帰の問い合わせの列 "+cte.Columns[index]+" の型が、始まりの行と次の段の行とで違います。");
                }
            }
            step=this.Query(query);

            NativeQuery Read(NativeQuery query){
                if(query.Stages.Any(static stage=>stage is not(NativeJoin or NativeFilter or NativeSelect))){throw Unknown();}
                return (query.RecursiveSourceColumns.IsDefault?query:query with{RecursiveSourceColumns=default,Table=previous})
                    with{Stages=[..query.Stages.Select(stage=>stage is NativeJoin join&&Reads(join.Right)?join with{Right=Read(join.Right)}:stage)]};
            }
        }finally{this.source.WorkTables=enclosing;}
        if(Depths(step,this.RecursiveCteName) is not[0]){throw Unknown();}
        return "WITH RECURSIVE "+this.RecursiveCteName+"("+this.ColumnList(cte.Columns)+") AS (SELECT "+string.Join(",",cte.Columns.Select((name,index)=>Fixed("a."+this.Quote(name),kinds[index])))
            +" FROM ("+this.Query(cte.Anchor)+") AS a UNION ALL "+step+") ";

        static NotSupportedException Unknown()=>new("再帰の問い合わせのうち、前の段の行をまとめたり、副問い合わせの中で読んだりする形は、MySQL の形で書けません。");
        static bool Reads(NativeQuery query)=>!query.RecursiveSourceColumns.IsDefault||query.Stages.OfType<NativeJoin>().Any(static join=>Reads(join.Right));
        // MySQL は、始まりの行の書き方だけで列の型と長さを決める。はっきり書かないと、次の段の小数が黙って丸められ、長い文字が入らない。
        static string Fixed(string text,SqlTypeDescriptor type)=>SqlTypeRules.IsBinary(type)?throw new NotSupportedException("バイト列の列を持つ再帰の問い合わせは、MySQL の形で書けません。")
            // 長さの決まっていない文字は、longtext を返す関数と並べて型をそろえる。CAST の長さは max_allowed_packet を超えられない。
            :!SqlTypeRules.IsString(type)?Typed(type,text):(type.Length>0?FormattableString.Invariant($"CAST({text} AS CHAR({type.Length}) CHARACTER SET utf8mb4)"):"IF(TRUE,"+text+",JSON_UNQUOTE(JSON_ARRAY()))")+(type.Collation is{} collation?" COLLATE "+Rule(collation):"");
        // 名前が出てくる所の、括弧の深さ。
        static List<int> Depths(string text,string name){
            var (depth,found)=(0,new List<int>());
            for(var index=0;index<text.Length;index++){
                if(string.CompareOrdinal(text,index,name,0,name.Length)==0){found.Add(depth);}
                if(text[index] is '\'' or '`'){
                    index=text.IndexOf(text[index],index+1);
                }else if(text[index]=='('){depth++;}
                else if(text[index]==')'){depth--;}
            }
            return found;
        }
    }
}
