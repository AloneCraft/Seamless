using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management.Components;

internal sealed record 計画コード範囲(string ID,int 開始,int 長さ);

internal sealed record 計画コード表示(string 名前,string 本文,int 開始行,計画コード範囲[] 範囲){
    internal CSharpHighlighting.Segment[] 色付き本文{get;}=CSharpHighlighting.Parse(本文);
    internal int[]? 元の行番号{get;init;}
    internal IEnumerable<int> 表示行番号=>this.元の行番号??Enumerable.Range(this.開始行,this.本文.Count(c=>c=='\n')+1);
    internal static 計画コード表示[] 元コード(ExecutionPlanDocument 計画,SourceSnapshot? ソース){
        if(ソース is null){return [];}
        var 位置=計画.Nodes.Where(ノード=>ノード.SourcePath is not null&&ノード.Length>0&&
                計画グラフ配置.層を取得(ノード)==計画表示層.元のクエリ)
            .Select(ノード=>(ノード,ファイル:DatabaseDesigner.ResolvePlanSourceFile(ソース,ノード.SourcePath!)))
            .Where(項目=>項目.ファイル is not null&&項目.ノード.Start>=0&&項目.ノード.Start<=項目.ファイル.Text.Length-項目.ノード.Length);
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:ソース.Defines??[]);
        return 位置.GroupBy(項目=>項目.ファイル!).SelectMany(組=>{
            var テキスト=SourceText.From(組.Key.Text);
            var 構文=SyntaxFactory.ParseCompilationUnit(組.Key.Text,options:options);
            var 宣言別=組.GroupBy(項目=>宣言を取得(構文,項目.ノード.Start,項目.ノード.Length)?.Span).ToArray();
            if(宣言別.Any(位置=>位置.Key is not null)){
                var 該当=宣言別.Where(位置=>位置.Key is not null).OrderByDescending(位置=>位置.Count()).First();
                if(計画.CallSite is{} 呼出&&DatabaseDesigner.ResolvePlanSourceFile(ソース,呼出.Path)==組.Key){
                    該当=宣言別.FirstOrDefault(位置=>位置.Key?.Contains(呼出.Start)==true)??該当;
                }
                var 範囲=該当.Key!.Value;
                var 開始行=テキスト.Lines.GetLineFromPosition(範囲.Start);
                var 先頭位置=範囲.Start;
                if(組.Key.Text.AsSpan(開始行.Start,範囲.Start-開始行.Start).Trim().IsEmpty){先頭位置=開始行.Start;}
                var 本体=組.Key.Text[先頭位置..範囲.End];
                var 頭="";
                var 末尾="";
                int[]? 行番号=null;
                if(構文.FindNode(範囲,getInnermostNodeForTie:true).Parent is ExtensionBlockDeclarationSyntax{CloseBraceToken.IsMissing:false} 拡張){
                    var 拡張行=テキスト.Lines.GetLineFromPosition(拡張.SpanStart);
                    var 閉じ行=テキスト.Lines.GetLineFromPosition(拡張.CloseBraceToken.SpanStart);
                    var 拡張始点=拡張.SpanStart;
                    if(組.Key.Text.AsSpan(拡張行.Start,拡張.SpanStart-拡張行.Start).Trim().IsEmpty){拡張始点=拡張行.Start;}
                    頭=組.Key.Text[拡張始点..拡張.OpenBraceToken.Span.End]+"\n";
                    末尾="\n"+new string(' ',拡張.SpanStart-拡張始点)+"}";
                    行番号=[..Enumerable.Range(拡張行.LineNumber+1,頭.Count(c=>c=='\n')),
                        ..Enumerable.Range(開始行.LineNumber+1,本体.Count(c=>c=='\n')+1),閉じ行.LineNumber+1];
                }
                return new[]{作成(組.Key.Path,頭+本体+末尾,開始行.LineNumber+1,
                    該当.Select(項目=>new 計画コード範囲(項目.ノード.Id,頭.Length+項目.ノード.Start-先頭位置,項目.ノード.Length))) with{元の行番号=行番号}};
            }
            var 先頭=Math.Max(0,テキスト.Lines.GetLineFromPosition(組.Min(項目=>項目.ノード.Start)).LineNumber-3);
            var 最後=Math.Min(テキスト.Lines.Count-1,テキスト.Lines.GetLineFromPosition(組.Max(項目=>項目.ノード.Start+項目.ノード.Length-1)).LineNumber+2);
            var 始点=テキスト.Lines[先頭].Start;
            var 断片=組.Key.Text.Substring(始点,テキスト.Lines[最後].End-始点);
            return new[]{作成(組.Key.Path,断片,先頭+1,組.Select(項目=>new 計画コード範囲(項目.ノード.Id,項目.ノード.Start-始点,項目.ノード.Length)))};
        }).ToArray();
    }

    private static MemberDeclarationSyntax? 宣言を取得(CompilationUnitSyntax 構文,int 開始,int 長さ)=>
        構文.FindToken(開始).Parent?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(宣言=>宣言 is PropertyDeclarationSyntax or MethodDeclarationSyntax&&宣言.Span.Contains(new TextSpan(開始,長さ)));

    internal static 計画コード表示[] 生成コード(統合実行計画? 計画,bool 計測か){
        if(計画 is null){return [];}
        var 表示=new List<計画コード表示>();
        foreach(var 元 in 計画.元計画){
            var コード=計測か?元.ProfiledGeneratedCode:元.GeneratedCode;
            if(コード?.BodyText is not{} 本文){continue;}
            try{GeneratedExecutionCodeValidator.Validate(コード);}catch(InvalidDataException){continue;}
            var ID一覧=元.Nodes.Select(ノード=>ノード.Id).ToHashSet(StringComparer.Ordinal);
            var 範囲一覧=コード.PlanRanges.Where(範囲=>ID一覧.Contains(範囲.NodeId)).ToArray();
            var 整形=本文;
            if(SyntaxFactory.ParseStatement(本文) is BlockSyntax{ContainsDiagnostics:false,ContainsDirectives:false}){
                整形=DatabaseDesigner.FormatCompactSource(本文).TrimEnd('\n');
            }
            var 位置=DatabaseDesigner.FormattedPositions(本文,整形,範囲一覧.SelectMany(範囲=>new[]{範囲.Start,範囲.Start+範囲.Length}).ToArray());
            表示.Add(作成(コード.MethodKey??元.MethodKey,整形,1,範囲一覧.Select((範囲,番号)=>
                new 計画コード範囲(計画.表示ID(元,範囲.NodeId),位置[番号*2],位置[番号*2+1]-位置[番号*2]))));
        }
        return 表示.ToArray();
    }

    private static 計画コード表示 作成(string 名前,string 本文,int 開始行,IEnumerable<計画コード範囲> 範囲){
        var 位置=new int[本文.Length+1];
        var 正規化=new System.Text.StringBuilder(本文.Length);
        for(var i=0;i<本文.Length;i++){
            位置[i]=正規化.Length;
            if(本文[i]=='\r'){
                if(i+1<本文.Length&&本文[i+1]=='\n'){continue;}
                正規化.Append('\n');
            }else{正規化.Append(本文[i]);}
        }
        位置[^1]=正規化.Length;
        var 対応=範囲.Select(値=>new 計画コード範囲(値.ID,位置[値.開始],位置[値.開始+値.長さ]-位置[値.開始]))
            .Where(値=>値.長さ>0).Distinct().OrderBy(値=>値.開始).ThenBy(値=>値.長さ).ToArray();
        return new(名前,正規化.ToString(),開始行,対応);
    }
}
