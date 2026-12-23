using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
namespace Seamless.Management.Server;
/// <summary>足りない移行コードのひな形を、Migration プロジェクトに書く。</summary>
internal static class MigrationSource{
    private static readonly Dictionary<string,string> Keywords=new(StringComparer.Ordinal){
        ["Boolean"]="bool",["Byte"]="byte",["SByte"]="sbyte",["Int16"]="short",["UInt16"]="ushort",["Int32"]="int",["UInt32"]="uint",["Int64"]="long",["UInt64"]="ulong",
        ["Single"]="float",["Double"]="double",["Decimal"]="decimal",["Char"]="char",["String"]="string",["Object"]="object"
    };
    /// <summary>作ったファイルの名前を返す。同じ名前のファイルがあれば、何も書かずに断る。</summary>
    internal static string[] Create(DevelopmentProjects projects,MigrationDraft[] drafts){
        if(drafts.Length==0){throw new ManagementException("Unsupported","ひな形では直せません。表示された理由を見て、Schema か Migration のソースを直してください。");}
        var directory=Path.GetDirectoryName(projects.MigrationProject)!;
        SourceWorkspace.CheckLinks(directory);
        var files=drafts.Select(draft=>(Name:ClassName(draft)+".cs",Text:Write(projects.Name,draft))).ToArray();
        foreach(var file in files){
            if(File.Exists(Path.Combine(directory,file.Name))){throw new ManagementException("Conflict",file.Name+" がもうあります。中を確認してください。上書きはしません。");}
        }
        foreach(var file in files){
            using var stream=new FileStream(Path.Combine(directory,file.Name),FileMode.CreateNew,FileAccess.Write);
            stream.Write(new UTF8Encoding(false).GetBytes(file.Text));
        }
        return files.Select(static file=>file.Name).ToArray();
    }
    internal static string Write(string solution,MigrationDraft draft){
        var source=Readable(draft.Source);
        var code=new StringBuilder();
        code.Append("extern alias previous;\nusing Seamless.Database;\n\nnamespace ").Append(solution).Append(".Migration;\n\n");
        code.Append("/// <summary>").Append(draft.Table).Append(" の今ある行を、新しい形へ移す。公開が終わると、このファイルは自動で消える。</summary>\n");
        code.Append("public abstract class ").Append(ClassName(draft)).Append(":BaseMigration<").Append(source).Append(',').Append(Readable(draft.Target)).Append(">{\n");
        code.Append("    public static void Migration(in ").Append(source).Append(" from");
        foreach(var column in draft.Columns){code.Append(",out ").Append(Readable(column.Type)).Append(' ').Append(Identifier(column.Name));}
        code.Append("){\n        // 今ある行に入れる値を、下の列に代入してください。from は今の行です。代入するまでビルドは通りません。\n");
        foreach(var column in draft.Columns){code.Append("        // ").Append(Identifier(column.Name)).Append("=…;\n");}
        if(draft.Removed.Length>0){
            code.Append("        // なくなる列: ").Append(string.Join("、",draft.Removed)).Append("。名前を変えただけなら、from.").Append(Identifier(draft.Removed[0])).Append(" のように今の値を代入してください。\n");
        }
        return code.Append("    }\n}\n").ToString();
    }
    private static string ClassName(MigrationDraft draft)=>draft.Table.Replace('.','_')+"Migration";
    private static string Identifier(string name)=>SyntaxFacts.GetKeywordKind(name)==SyntaxKind.None?name:"@"+name;
    /// <summary>機械的に付けた @ と、int などの長い名前を、人が書く形に直す。</summary>
    internal static string Readable(string type){
        type=Regex.Replace(type,@"@(\w+)",static match=>Identifier(match.Groups[1].Value));
        type=Regex.Replace(type,@"global::System\.(\w+)(?![\w.])",static match=>Keywords.GetValueOrDefault(match.Groups[1].Value,match.Value));
        return Regex.Replace(type,@"^global::System\.Nullable<(.+)>$","$1?");
    }
}
