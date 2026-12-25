using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.Compilation;

/// <summary>ビュー、関数、手続きを、使われる物が先になる順に並べる。</summary>
internal static class SqlObjectOrder{
    /// <remarks>
    /// 名前を引用符で囲む製品（PostgreSQL と Oracle）の書き手は、いつも「"スキーマ"."名前"」と書く。書いた文から、その形だけを拾う。
    /// 同じ順番に決まるように、もとの並びをできるだけ保つ。
    /// </remarks>
    internal static IReadOnlyList<ExportSourceDefinition> Sort(IReadOnlyList<ExportSourceDefinition> definitions){
        var places=definitions.Select(static (item,index)=>((item.Schema,item.Name),index)).ToDictionary();
        var needed=definitions.Select(item=>new[]{item.Definition}.Concat(item.Following).SelectMany(References).Where(places.ContainsKey).Select(name=>places[name]).ToHashSet()).ToArray();
        var result=new List<ExportSourceDefinition>();
        var state=new int[definitions.Count];
        for(var index=0;index<definitions.Count;index++){Visit(index);}
        return result;

        void Visit(int index){
            if(state[index]==2){return;}
            if(state[index]==1){throw new InvalidDataException($"{definitions[index].Schema}.{definitions[index].Name} — ビューや関数が互いに使い合っているため、作る順番が決まりません。");}
            state[index]=1;
            foreach(var other in needed[index].Where(other=>other!=index).Order()){Visit(other);}
            state[index]=2;
            result.Add(definitions[index]);
        }
    }
    /// <summary>文の中の「"スキーマ"."名前"」を順に返す。文字の定数の中は見ない。</summary>
    internal static IEnumerable<(string Schema,string Name)> References(string sql){
        string? previous=null;
        for(var index=0;index<sql.Length;index++){
            var mark=sql[index];
            if(mark is not ('"' or '\'')){
                previous=null;
                continue;
            }
            var text=new StringBuilder();
            for(index++;index<sql.Length&&(sql[index]!=mark||index+1<sql.Length&&sql[index+1]==mark);index++){
                if(sql[index]==mark){index++;}
                text.Append(sql[index]);
            }
            if(mark=='\''){
                previous=null;
                continue;
            }
            if(previous is not null){yield return (previous,text.ToString());}
            previous=null;
            if(index+2<sql.Length&&sql[index+1]=='.'&&sql[index+2]=='"'){
                previous=text.ToString();
                index++;
            }
        }
    }
}
