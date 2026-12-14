using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
namespace Seamless.Rel.Editor;
// VS の編集前に全ファイルの原文と UTF-16 範囲を検証する。差分表示と適用は同じ置換を使う。
internal sealed class RelationalChanges{
    internal readonly string FileName;
    internal readonly string Result;
    internal readonly string Before;
    internal readonly string After;
    internal readonly List<(int Start,int Length,string Text)> Replacements=new();
    internal RelationalChanges(string path,string original,JToken change){
        this.FileName=path;
        using var sha=SHA256.Create();
        var hash=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(original))).Replace("-","");
        if((string)change["_seamlessOriginalSha256"]!=hash){
            throw new InvalidOperationException(path+" の内容が解析時と異なります。編集中の C# を保存し、REL で操作をやり直してください。");
        }
        if(change["edits"] is not JArray{Count:>0} edits){throw new InvalidDataException("変更内容がありません。");}
        var lines=original.Split('\n');
        var starts=new int[lines.Length];
        for(int i=1;i<lines.Length;i++){starts[i]=starts[i-1]+lines[i-1].Length+1;}
        int Offset(int line,int column){
            if(line<0||line>=lines.Length||column<0||column>lines[line].TrimEnd('\r').Length){
                throw new InvalidDataException(path+" の変更範囲が行の外にあります。");
            }
            return starts[line]+column;
        }
        var result=new StringBuilder();
        var before=new SortedSet<int>();
        var after=new SortedSet<int>();
        int position=0,delta=0;
        foreach(var edit in edits.OrderBy(e=>(int)e["range"]["start"]["line"]).ThenBy(e=>(int)e["range"]["start"]["character"])){
            var start=edit["range"]["start"];
            var end=edit["range"]["end"];
            int line=(int)start["line"],last=(int)end["line"];
            int from=Offset(line,(int)start["character"]),to=Offset(last,(int)end["character"]);
            if(to<from||from<position||this.Replacements.Count>0&&this.Replacements[this.Replacements.Count-1].Start==from){
                throw new InvalidDataException(path+" の変更範囲が逆順または重複しています。");
            }
            var text=(string)edit["newText"]??throw new InvalidDataException("置換後の文字列がありません。");
            this.Replacements.Add((from,to-from,text));
            result.Append(original,position,from-position).Append(text);
            position=to;
            int added=text.Count(c=>c=='\n');
            for(int i=line;i<=last;i++){before.Add(i);}
            for(int i=line+delta;i<=line+delta+added;i++){after.Add(i);}
            delta+=added-(last-line);
        }
        this.Result=result.Append(original,position,original.Length-position).ToString();
        this.Before=Display(before,lines);
        this.After=Display(after,this.Result.Split('\n'));
    }
    private static string Display(IEnumerable<int> indexes,string[] lines)=>
        string.Join(Environment.NewLine,indexes.Select(i=>(i+1)+"   "+lines[i].TrimEnd('\r')));
}
