using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Database;
namespace Seamless.Management.Server;
/// <summary>名前の変更の記録を Schema のソースへ書き、移行のときに読む。</summary>
internal static class RenameRecords{
    internal const string FileName="名前の変更の記録.cs";
    private const string Header="// 一覧で表や列の名前を変えた記録です。DB はこれを読んで、保存済みのデータを新しい名前へ移します。消さないでください。";
    internal static Definition Append(Definition definition,string table,string? column,string newName){
        static string Text(string? value)=>value is null?"null":SymbolDisplay.FormatLiteral(value,true);
        var files=definition.Source.Files.ToList();
        var index=files.FindIndex(file=>file.Path==FileName);
        var newline=SourceNewLine.Of(files[0].Text);
        var before=index<0?Header+newline:files[index].Text;
        if(!before.EndsWith('\n')){before+=newline;}
        var text=before+$"[assembly:Seamless.Database.Renamed({DateTime.UtcNow.Ticks}L,{Text(table)},{Text(column)},{Text(newName)})]"+newline;
        if(index<0){files.Add(new(FileName,text));}
        else{files[index]=files[index] with{Text=text};}
        return definition with{Source=definition.Source with{Files=files.ToArray(),Revision=Guid.NewGuid().ToString("N")}};
    }
    /// <summary>古い版の表と列が、新しい版で何という名前になるか。古い版にすでにある記録は適用済みとして扱う。</summary>
    internal static (Dictionary<string,string> Tables,Dictionary<(string Table,string Column),string> Columns) Read(Assembly before,Assembly after,
        IReadOnlyDictionary<string,DatabaseTableDeclaration> previous){
        static (long,string,string?,string) Key(RenamedAttribute item)=>(item.Stamp,item.Table,item.Column,item.NewName);
        var applied=before.GetCustomAttributes<RenamedAttribute>().Select(Key).ToHashSet();
        var tables=previous.Keys.ToDictionary(path=>path,StringComparer.Ordinal);
        var columns=previous.Values.SelectMany(table=>TypedMigration.Fields(table).Keys.Select(column=>(Table:table.Path,Column:column))).ToDictionary(key=>key,key=>key.Column);
        foreach(var record in after.GetCustomAttributes<RenamedAttribute>().Where(item=>!applied.Contains(Key(item))).OrderBy(item=>item.Stamp)){
            // 古い版より後に足した表や列の記録は、移すデータがないので当てはまらない。
            var source=tables.SingleOrDefault(item=>item.Value==record.Table).Key;
            if(source is null){continue;}
            if(record.Column is null){
                tables[source]=record.Table[..(record.Table.LastIndexOf('.')+1)]+record.NewName;
                continue;
            }
            foreach(var key in columns.Where(item=>item.Key.Table==source&&item.Value==record.Column).Select(item=>item.Key).ToArray()){columns[key]=record.NewName;}
        }
        return (tables,columns);
    }
}
