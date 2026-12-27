using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

/// <summary>書けるが、元の DB と答えが変わりうる所。</summary>
[Flags]
internal enum MySqlNotes{
    None=0,
    /// <summary>時差の付いた日時。世界標準時にするので、元の時差が消える。</summary>
    Offset=1,
    /// <summary>文字の並び順や大小で、答えが決まる。</summary>
    Order=2,
    /// <summary>先頭の行だけを取る。</summary>
    First=4,
    /// <summary>日本語の照合順序で比べる。</summary>
    Japanese=8
}

// 書いた定義の、元の DB と違う所を集める。
internal sealed partial class MySqlWriter{
    private const string order="MySQL は、一部の記号と漢字の並び順が元の DB と違います。たとえば、元の DB は「(」を「‘」より前に、MySQL は後ろに並べます。";
    /// <summary>「ー」のある文字の比べ方の違い。</summary>
    internal const string LongVowel="MySQL に、日本語の照合順序と全部同じ比べ方の物はありません。「ー」のある文字だけ、答えが変わることがあります。たとえば「ああ」と「あー」を、元の DB は同じとし、MySQL は別とします。";
    private MySqlNotes noted;
    /// <summary>元の DB と違う所を入れる先。無ければ集めない。</summary>
    internal ICollection<CompatibilityIssue>? Differences{get;init;}
    private (string Before,string After) First(string limit){
        this.noted|=MySqlNotes.First;
        return ("",limit);
    }
    // 文字の番号の順は、MySQL でも同じになる。
    private void NoteOrder(SqlTypeDescriptor type){
        if(SqlTypeRules.IsString(type)&&!SqlCollation.Get(this.Collation(type)).IsBinary){this.noted|=MySqlNotes.Order;}
    }
    internal override IReadOnlyList<string> Object(NativeQueryDefinition definition,IEnumerable<NativeQueryDefinition> queries){
        this.noted=MySqlNotes.None;
        var statements=base.Object(definition,queries);
        if(definition.Query is{} query&&this.types.After(query).Values.Any(static type=>type?.Name=="datetimeoffset")){this.noted|=MySqlNotes.Offset;}
        this.Report(definition.IsProcedure?CompatibilityObjectKind.StoredProcedure:CompatibilityObjectKind.View,definition.Schema,definition.Name,definition.Parameters);
        return statements;
    }
    private void Report(CompatibilityObjectKind kind,string schema,string name,ImmutableArray<NativeParameter> inputs){
        if(this.Differences is not{} differences){return;}
        string[] moments=[..inputs.Where(input=>this.types.Variables.GetValueOrDefault(input.Name)?.Name=="datetimeoffset").Select(static input=>input.Name)];
        if(moments.Length!=0){this.noted|=MySqlNotes.Offset;}
        foreach(var issue in this.Notes(kind,schema,name,null,moments)){differences.Add(issue);}
    }
    /// <summary>書いた式の、元の DB と違う所。読むと空になる。</summary>
    internal IReadOnlyList<CompatibilityIssue> Notes(CompatibilityObjectKind kind,string schema,string name,string? column=null,params string[] moments){
        var found=this.noted;
        this.noted=MySqlNotes.None;
        var result=new List<CompatibilityIssue>();
        if(found.HasFlag(MySqlNotes.Offset)){
            Add("MYSQL_TIME_OFFSET","時差の付いた日時は、世界標準時の日時にします。元の時差は消えます。たとえば「2026-01-01 08:00 +09:00」は「2025-12-31 23:00」になります。"
                +(moments.Length==0?"":"引数 "+string.Join("、",moments)+" には、世界標準時の日時を渡してください。"));
        }
        if(found.HasFlag(MySqlNotes.Order)){
            Add("MYSQL_TEXT_ORDER",order+(found.HasFlag(MySqlNotes.First)?"先頭の行だけを取る所があるので、行の順番だけでなく、選ばれる行も変わることがあります。":"行の順番や、文字の大小で決まる答えが変わることがあります。"));
        }
        if(found.HasFlag(MySqlNotes.Japanese)){Add("MYSQL_TEXT_EQUALITY",LongVowel);}
        return result;

        void Add(string code,string text)=>result.Add(new(kind,schema,name,column,code,text,[]));
    }
}
