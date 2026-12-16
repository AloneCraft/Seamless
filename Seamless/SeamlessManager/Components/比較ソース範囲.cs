using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.Management.Components;

internal sealed class 比較ソース範囲{
    private readonly TextLineCollection 元の行;
    private readonly int[] 元位置;
    private readonly int[] 表示行位置;
    public string 本文{get;}
    public int[] 行番号{get;}

    public 比較ソース範囲(string 原文,ObjectDefinitionPart[] 部分){
        var 正規化=原文.EditorLines();
        var ソース=SourceText.From(正規化);
        // Roslyn は NEL、LS、PS でも行を分ける。表示行の索引だけ同じ長さの空白で作る。
        this.元の行=正規化.AsSpan().IndexOfAny('\u0085','\u2028','\u2029')<0?ソース.Lines:
            SourceText.From(正規化.Replace('\u0085',' ').Replace('\u2028',' ').Replace('\u2029',' ')).Lines;
        var 構文=CSharpSyntaxTree.ParseText(ソース,new CSharpParseOptions(LanguageVersion.CSharp14)).GetCompilationUnitRoot();
        var 行一覧=new SortedSet<int>();
        void 行を加える(int 開始,int 終了){
            var 先頭=this.元の行.GetLineFromPosition(開始).LineNumber;
            var 末尾=this.元の行.GetLineFromPosition(Math.Max(開始,終了-1)).LineNumber;
            for(var 行=先頭;行<=末尾;行++){行一覧.Add(行);}
        }
        foreach(var 宣言 in 部分){
            if(宣言.Start<0||宣言.Start>原文.Length-宣言.Length){continue;}
            var 開始=コードエディター.表示長(原文.AsSpan(0,宣言.Start));
            var 終了=開始+コードエディター.表示長(原文.AsSpan(宣言.Start,宣言.Length));
            行を加える(開始,終了);
            var 位置=開始;
            while(位置<終了&&char.IsWhiteSpace(ソース[位置])){位置++;}
            if(位置>=終了){continue;}
            foreach(var 宣言前 in 構文.Externs.Cast<SyntaxNode>().Concat(構文.Usings)){
                行を加える(宣言前.SpanStart,宣言前.Span.End);
            }
            foreach(var 外枠 in 構文.FindToken(位置).Parent!.AncestorsAndSelf().Where(値=>値 is BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax or ExtensionBlockDeclarationSyntax)){
                if(外枠.FullSpan.Start>=開始&&外枠.FullSpan.End<=終了){continue;}
                var 開き=外枠.ChildTokens().FirstOrDefault(値=>値.IsKind(SyntaxKind.OpenBraceToken)||外枠 is FileScopedNamespaceDeclarationSyntax&&値.IsKind(SyntaxKind.SemicolonToken));
                if(開き.RawKind!=0&&!開き.IsMissing){行を加える(外枠.SpanStart,開き.Span.End);}
                var 閉じ=外枠.ChildTokens().LastOrDefault(値=>値.IsKind(SyntaxKind.CloseBraceToken));
                if(閉じ.RawKind!=0&&!閉じ.IsMissing){行を加える(閉じ.SpanStart,閉じ.Span.End);}
                if(外枠 is BaseNamespaceDeclarationSyntax 名前空間){
                    foreach(var 宣言前 in 名前空間.Externs.Cast<SyntaxNode>().Concat(名前空間.Usings)){
                        行を加える(宣言前.SpanStart,宣言前.Span.End);
                    }
                }
            }
        }
        this.行番号=行一覧.Select(行=>行+1).ToArray();
        this.元位置=new int[行一覧.Count];
        this.表示行位置=new int[行一覧.Count];
        var 表示=new System.Text.StringBuilder();
        var 番号=0;
        foreach(var 行 in 行一覧){
            if(番号>0){表示.Append('\n');}
            var 範囲=this.元の行[行].Span;
            this.元位置[番号]=範囲.Start;
            this.表示行位置[番号++]=表示.Length;
            表示.Append(正規化.AsSpan(範囲.Start,範囲.Length));
        }
        this.本文=表示.ToString();
    }

    public int 表示位置(int 位置)=>変換(位置,this.元位置,this.表示行位置);
    internal bool 元位置を表示するか(int 位置)=>Array.BinarySearch(this.行番号,this.元の行.GetLineFromPosition(位置).LineNumber+1)>=0;
    public int 元の位置(int 位置)=>変換(位置,this.表示行位置,this.元位置);
    private static int 変換(int 位置,int[] 開始,int[] 対応){
        var 番号=Array.BinarySearch(開始,位置);
        if(番号<0){番号=~番号-1;}
        return 番号>=0?対応[番号]+位置-開始[番号]:-1;
    }
}
