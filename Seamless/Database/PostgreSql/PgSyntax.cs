using System.Text;
using Google.Protobuf;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL 自身の構文の部品で SQL を読む。読めない文は、位置を付けて断る。</summary>
/// <param name="text">読む SQL。</param>
/// <param name="whole">text が、ある本体から切り出した物なら、本体の全体。断る理由の位置は、本体の中での位置になる。</param>
/// <param name="shift">text の先頭の、本体の中での位置。</param>
internal sealed class PgSyntax(string text,string? whole=null,int shift=0){
    // 目録から来る定義は長くても数万文字。壊れた定義や、わざと深くした定義で止まらないように、上限を置く。
    private const int LengthLimit=1_000_000;

    /// <summary>1つの SELECT 文として読む。</summary>
    internal Pg.SelectStmt Query(){
        if(text.Length>LengthLimit){throw new TranslationUnsupportedException("PGT001","定義が長すぎます。",1,1);}
        var parsed=Read(()=>Pg.Parser.Parse(text));
        if(!parsed.IsSuccess){throw this.Invalid(parsed.Error);}
        if(parsed.Value.Stmts is not [{Stmt.SelectStmt:{} select}]){throw new TranslationUnsupportedException("PGT002","1つの SELECT 文だけの定義ではありません。",1,1);}
        return select;
    }
    /// <summary>1つの文として読む。</summary>
    internal Pg.Node Statement(){
        if(text.Length>LengthLimit){throw new TranslationUnsupportedException("PGT001","定義が長すぎます。",1,1);}
        var parsed=Read(()=>Pg.Parser.Parse(text));
        if(!parsed.IsSuccess){throw this.Invalid(parsed.Error);}
        return parsed.Value.Stmts is [{Stmt:{} statement}]?statement:throw this.Unsupported(0,"PGT002","1つの文だけではありません。");
    }
    /// <summary>1つの CREATE FUNCTION か CREATE PROCEDURE の文として読む。</summary>
    internal Pg.CreateFunctionStmt Function()=>this.Statement().CreateFunctionStmt??throw new TranslationUnsupportedException("PGT002","1つの関数の定義ではありません。",1,1);
    /// <summary>1つの式として読む。</summary>
    internal Pg.Node Expression(){
        if(text.Length>LengthLimit){throw new TranslationUnsupportedException("PGT001","式が長すぎます。",1,1);}
        var parsed=Read(()=>Pg.Parser.ParseExpression(text));
        return parsed.IsSuccess?parsed.Value:throw this.Invalid(parsed.Error);
    }
    private static T Read<T>(Func<T> parse){
        try{return parse();}catch(InvalidProtocolBufferException error){throw new TranslationUnsupportedException("PGT001","定義の入れ子が深すぎて読めません。"+error.Message,1,1);}
    }
    private TranslationUnsupportedException Invalid(Pg.Error? error){
        var (line,column)=this.Position(error is{CursorPos:>0}?error.GetCursorCharOffset(text) is>=0 and var offset?offset:0:0);
        return new("PGT002","SQL を読めません。"+error?.Message,line,column);
    }
    private (int Line,int Column) Position(int offset){
        var source=whole??text;
        var before=source.AsSpan(0,Math.Clamp(offset+shift,0,source.Length));
        return(before.Count('\n')+1,before.Length-before.LastIndexOf('\n'));
    }
    /// <summary>構文の木の、すべての部品。</summary>
    internal static IEnumerable<IMessage> Parts(IMessage node){
        yield return node;
        foreach(var field in node.Descriptor.Fields.InFieldNumberOrder().Where(static field=>field.FieldType==Google.Protobuf.Reflection.FieldType.Message)){
            var value=field.Accessor.GetValue(node);
            foreach(var child in value is global::System.Collections.IEnumerable list and not IMessage?list.Cast<IMessage>():value is IMessage single?[single]:[]){
                foreach(var part in Parts(child)){yield return part;}
            }
        }
    }
    /// <summary>構文の位置を付けて、断る理由を作る。</summary>
    /// <param name="location">構文の部品が返す、UTF-8 のバイトでの位置。分からなければ -1。</param>
    internal TranslationUnsupportedException Unsupported(int location,string code,string message){
        var bytes=location<=0?0:Math.Min(location,Encoding.UTF8.GetByteCount(text));
        var (line,column)=this.Position(bytes==0?0:Encoding.UTF8.GetCharCount(Encoding.UTF8.GetBytes(text),0,bytes));
        return new(code,message,line,column);
    }
}
