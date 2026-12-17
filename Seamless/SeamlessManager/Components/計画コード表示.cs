extern alias DatabaseModel;
using RelLexer=DatabaseModel::Shared.Database.Generation.RelationalLexer;
using RelKind=DatabaseModel::Shared.Database.Generation.RelationalTokenKind;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management.Components;

internal sealed record 計画コード範囲(string ID,int 開始,int 長さ);

internal sealed record 計画コード表示(string 名前,string 本文,int 開始行,計画コード範囲[] 範囲){
    private static long 次の表示ID;
    internal string 表示ID{get;}=Interlocked.Increment(ref 次の表示ID).ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal CSharpHighlighting.Segment[] 色付き本文{get;}=SourceEditor.IsRelationalPath(名前)?関係式の色分け(本文):CSharpHighlighting.Parse(本文);
    internal IEnumerable<int> 表示行番号{get;}=Enumerable.Range(開始行,本文.AsSpan().Count('\n')+1);
    private static CSharpHighlighting.Segment[] 関係式の色分け(string 本文){
        var 字句=RelLexer.Lex(本文,[]);
        var 結果=new List<CSharpHighlighting.Segment>();
        var 位置=0;
        void 追加(int 開始,int 終了,string 色){
            if(開始>位置){結果.Add(new(本文[位置..開始],null));}
            結果.Add(new(本文[開始..終了],色));
            位置=終了;
        }
        var 前=RelKind.NewLine;
        var 宣言か=false;
        var 前末尾=0;
        for(var i=0;i<字句.Length;i++){
            var 語=字句[i];
            if(語.Kind is RelKind.Indent or RelKind.Dedent){continue;}
            var 開始=語.Span.Start;
            // 字句解析器が読み飛ばす隙間だけでコメントを探す。文字列や引用名の中は走査しない。
            for(var j=前末尾;j+1<開始;j++){
                if(本文[j]!='/'||本文[j+1] is not ('/' or '*')){continue;}
                var 行末か=本文[j+1]=='/';
                var 終端=行末か?本文.IndexOf('\n',j+2):本文.IndexOf("*/",j+2,StringComparison.Ordinal);
                var 末尾=終端<0?開始:Math.Min(開始,終端+(行末か?0:2));
                追加(j,末尾,"comment");
                j=末尾-1;
            }
            var 次=i+1<字句.Length?字句[i+1].Kind:RelKind.EndOfFile;
            if(語.Kind==RelKind.NewLine){宣言か=false;}
            if(前==RelKind.NewLine&&語.Kind==RelKind.Identifier&&語.Span.Column==1){宣言か=true;}
            var 色=語.Kind switch{
                >=RelKind.Rec and <=RelKind.Null=>"keyword",
                >=RelKind.IntegerLiteral and <=RelKind.DoubleLiteral=>"number",
                RelKind.StringLiteral=>"string",
                RelKind.Parameter=>"variable",
                RelKind.Identifier when 前==RelKind.Dot=>"member",
                RelKind.Identifier when 本文[開始]!='`'&&語.Text is "int" or "long" or "decimal" or "double" or "string" or "bool"=>"type",
                RelKind.Identifier when 次==RelKind.OpenParen=>"function",
                RelKind.Identifier when 次==RelKind.Dot||前 is RelKind.Rec or RelKind.Join or RelKind.Matching or RelKind.Union or RelKind.Intersect or RelKind.Except or RelKind.Divide=>"relation",
                RelKind.Identifier when 宣言か&&前==RelKind.Equals=>"relation",
                RelKind.Identifier when 前==RelKind.NewLine&&(次!=RelKind.Equals||語.Span.Column==1)=>"relation",
                RelKind.Identifier=>"variable",
                _=>null
            };
            if(色 is not null){追加(開始,語.Span.End,色);}
            if(前==RelKind.Equals||語.Kind==RelKind.Pipe){宣言か=false;}
            前末尾=語.Span.End;
            前=語.Kind;
        }
        if(位置<本文.Length){結果.Add(new(本文[位置..],null));}
        return 結果.ToArray();
    }
    internal static 計画コード表示 展開コード(ExecutionPlanDocument 計画,string 本文){
        var 範囲=new List<計画コード範囲>();
        foreach(var 元 in 計画.Nodes){
            if(int.TryParse(元.Properties.GetValueOrDefault(DatabaseDesigner.DisplayStart),out var 開始)&&
                int.TryParse(元.Properties.GetValueOrDefault(DatabaseDesigner.DisplayLength),out var 長さ)&&
                開始>=0&&長さ>0&&開始<=本文.Length-長さ){範囲.Add(new(元.Id,開始,長さ));}
        }
        return 作成(表示文言.取得("呼び出し先を展開（表示用）"),本文,1,範囲);
    }
    internal static SourceFile? 対応ファイル(SourceSnapshot? ソース,ExecutionPlanNode ノード){
        if(ソース is null||ノード.SourcePath is null||ノード.Start<0||ノード.Length<=0){return null;}
        var ファイル=DatabaseDesigner.ResolvePlanSourceFile(ソース,ノード.SourcePath);
        return ファイル is not null&&ノード.Start<=ファイル.Text.Length-ノード.Length?ファイル:null;
    }
    internal static 計画コード表示[] 元コード(ExecutionPlanDocument 計画,SourceSnapshot? ソース){
        if(ソース is null){return [];}
        var 位置=計画.Nodes.Where(ノード=>計画グラフ配置.層を取得(ノード)==計画表示層.元のクエリ)
            .Select(ノード=>(ノード,ファイル:対応ファイル(ソース,ノード)))
            .Where(項目=>項目.ファイル is not null);
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:ソース.Defines??[]);
        return 位置.GroupBy(項目=>項目.ファイル!).SelectMany(組=>{
            var テキスト=SourceText.From(組.Key.Text);
            if(SourceEditor.IsRelationalPath(組.Key.Path)){
                var 開始=組.Min(項目=>項目.ノード.Start);
                var 終端=組.Max(項目=>項目.ノード.Start+項目.ノード.Length);
                var 宣言=DatabaseDesigner.RelationalDeclarationRanges(組.Key.Text)
                    .FirstOrDefault(項目=>項目.Start<=開始&&項目.Start+項目.Length>=終端);
                if(宣言.Length>0){開始=宣言.Start;終端=開始+宣言.Length;}
                return new[]{作成(組.Key.Path,組.Key.Text[開始..終端],テキスト.Lines.GetLineFromPosition(開始).LineNumber+1,
                    組.Select(項目=>new 計画コード範囲(項目.ノード.Id,項目.ノード.Start-開始,項目.ノード.Length)))};
            }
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
                if(構文.FindNode(範囲,getInnermostNodeForTie:true).Parent is ExtensionBlockDeclarationSyntax{CloseBraceToken.IsMissing:false} 拡張){
                    var 拡張行=テキスト.Lines.GetLineFromPosition(拡張.SpanStart);
                    var 拡張始点=拡張.SpanStart;
                    if(組.Key.Text.AsSpan(拡張行.Start,拡張.SpanStart-拡張行.Start).Trim().IsEmpty){拡張始点=拡張行.Start;}
                    頭=組.Key.Text[拡張始点..拡張.OpenBraceToken.Span.End]+"\n";
                    末尾="\n"+new string(' ',拡張.SpanStart-拡張始点)+"}";
                }
                return new[]{作成(組.Key.Path,頭+本体+末尾,開始行.LineNumber+1,
                    該当.Select(項目=>new 計画コード範囲(項目.ノード.Id,頭.Length+項目.ノード.Start-先頭位置,項目.ノード.Length)))};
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

    internal static (計画コード表示[] 整形,計画コード表示[] 原文,GeneratedExecutionCode?[] 検証済み,bool 不正あり) 生成コード(統合実行計画? 計画,bool 計測か,bool ブロック範囲か=false){
        if(計画 is null){return ([],[],[],false);}
        var 表示=new List<計画コード表示>(計画.元計画.Length);
        var 原文=new List<計画コード表示>(計画.元計画.Length);
        var 検証済み=new GeneratedExecutionCode?[計画.元計画.Length];
        var 不正あり=false;
        for(var 原番号=0;原番号<計画.元計画.Length;原番号++){
            var 元=計画.元計画[原番号];
            var コード=計測か?元.ProfiledGeneratedCode:元.GeneratedCode;
            if(コード?.BodyText is not{} 本文){continue;}
            try{GeneratedExecutionCodeValidator.Validate(コード);}
            catch(InvalidDataException){不正あり=true;continue;}
            検証済み[原番号]=コード;
            var ID一覧=元.Nodes.Select(ノード=>ノード.Id).ToHashSet(StringComparer.Ordinal);
            var 範囲一覧=コード.PlanRanges.Where(範囲=>ID一覧.Contains(範囲.NodeId))
                .Select(範囲=>範囲 with{NodeId=計画.表示ID(元,範囲.NodeId)}).ToList();
            if(ブロック範囲か){
                foreach(var ブロック in コード.Blocks){
                    var 範囲=計画グラフ配置.生成操作範囲(ブロック);
                    if(範囲.長さ>0){範囲一覧.Add(new(計画グラフ配置.生成ブロックID(計画.計画,原番号,ブロック.Id),範囲.開始,範囲.長さ));}
                }
            }
            var 本文範囲=範囲一覧.Select(項目=>new 計画コード範囲(項目.NodeId,項目.Start,項目.Length)).ToArray();
            var 名前=コード.MethodKey??元.MethodKey;
            表示.Add(作成(名前,本文,1,本文範囲));
            原文.Add(new(名前,本文,1,本文範囲));
        }
        return (表示.ToArray(),原文.ToArray(),検証済み,不正あり);
    }

    private static string 長い式を改行(string 本文){
        const string 外枠="static class __Display {\n";
        var 構文=SyntaxFactory.ParseCompilationUnit(外枠+本文+"\n}",options:new CSharpParseOptions(LanguageVersion.CSharp14));
        var 本体=SourceText.From(本文);
        var 改行=new SortedDictionary<int,TextChange>();
        foreach(var 語 in 構文.DescendantTokens()){
            var 位置=語.SpanStart-外枠.Length;
            if(位置<0||位置>=本文.Length){continue;}
            var 行=本体.Lines.GetLineFromPosition(位置);
            if(行.Span.Length<72){continue;}
            var 字下げ=語.Parent switch{
                MemberAccessExpressionSyntax{Parent:InvocationExpressionSyntax} 参照 when 参照.OperatorToken==語=>12,
                ArrowExpressionClauseSyntax 式 when 式.ArrowToken==語=>8,
                SelectClauseSyntax 選択 when 選択.SelectKeyword==語=>8,
                _=>0
            };
            if(字下げ==0){continue;}
            var 開始=位置;
            while(開始>行.Start&&本文[開始-1] is ' ' or '\t'){開始--;}
            if(開始>行.Start){改行[開始]=new(TextSpan.FromBounds(開始,位置),"\n"+new string(' ',字下げ));}
        }
        return 改行.Count==0?本文:本体.WithChanges(改行.Values).ToString();
    }
    internal static 計画コード表示 作成(string 名前,string 本文,int 開始行,IEnumerable<計画コード範囲> 範囲){
        var 対応範囲=範囲.ToArray();
        if(!SourceEditor.IsRelationalPath(名前)){
            var 整形=DatabaseDesigner.FormatCompactSource(本文).TrimEnd('\n');
            if(整形==本文.TrimEnd('\n')){
                var options=new CSharpParseOptions(LanguageVersion.CSharp14);
                var wrapper=SyntaxFactory.ParseCompilationUnit("class __PlanCode {\n"+本文+"\n}",options:options);
                if(!wrapper.ContainsDiagnostics&&wrapper.Members is [ClassDeclarationSyntax{Members:[var member]}]){
                    整形=member.WithoutLeadingTrivia().NormalizeWhitespace(eol:"\n").ToFullString().Trim();
                }
            }
            整形=長い式を改行(整形);
            if(本文!=整形){
                var 写像=DatabaseDesigner.FormattedPositions(本文,整形,対応範囲.SelectMany(値=>new[]{値.開始,値.開始+値.長さ}).ToArray());
                対応範囲=写像.Length!=対応範囲.Length*2?[]:対応範囲.Select((値,i)=>値 with{開始=写像[i*2],長さ=写像[i*2+1]-写像[i*2]}).Where(値=>値.開始>=0&&値.長さ>0).ToArray();
                本文=整形;
            }
        }
        var 有効=対応範囲.Where(値=>値.開始>=0&&値.長さ>0&&値.開始<=本文.Length-値.長さ);
        var 正規化=本文;
        if(本文.Contains('\r')){
            正規化=本文.EditorLines();
            if(正規化.Length!=本文.Length&&対応範囲.Length!=0){
                // CRLFのCRだけが消える。範囲が重なるので、両端より前に消える個数を別々に求める。
                var 削除=new int[本文.Length-正規化.Length];
                var 位置=0;
                for(var i=0;i<削除.Length;i++){
                    削除[i]=本文.IndexOf("\r\n",位置,StringComparison.Ordinal);
                    位置=削除[i]+2;
                }
                int 表示位置(int 元){
                    var 番号=Array.BinarySearch(削除,元);
                    return 元-(番号<0?~番号:番号);
                }
                有効=有効.Select(値=>{
                    var 開始=表示位置(値.開始);
                    return new 計画コード範囲(値.ID,開始,表示位置(値.開始+値.長さ)-開始);
                }).Where(値=>値.長さ>0);
            }
        }
        var 対応=有効.Distinct().OrderBy(値=>値.開始).ThenBy(値=>値.長さ).ToArray();
        return new(名前,正規化,開始行,対応);
    }
}
