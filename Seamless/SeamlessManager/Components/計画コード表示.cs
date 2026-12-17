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
                if(構文.FindNode(範囲,getInnermostNodeForTie:true).AncestorsAndSelf().OfType<ExtensionBlockDeclarationSyntax>().FirstOrDefault(item=>!item.CloseBraceToken.IsMissing) is{} 拡張){
                    var 拡張行=テキスト.Lines.GetLineFromPosition(拡張.SpanStart);
                    var 拡張始点=拡張.SpanStart;
                    if(組.Key.Text.AsSpan(拡張行.Start,拡張.SpanStart-拡張行.Start).Trim().IsEmpty){拡張始点=拡張行.Start;}
                    頭=組.Key.Text[拡張始点..拡張.OpenBraceToken.Span.End]+"\n";
                    末尾="\n"+new string(' ',拡張.SpanStart-拡張始点)+"}";
                    if(拡張.Parent is ClassDeclarationSyntax{CloseBraceToken.IsMissing:false} 外クラス){
                        var クラス行=テキスト.Lines.GetLineFromPosition(外クラス.SpanStart);
                        var クラス始点=外クラス.SpanStart;
                        if(組.Key.Text.AsSpan(クラス行.Start,外クラス.SpanStart-クラス行.Start).Trim().IsEmpty){クラス始点=クラス行.Start;}
                        頭=組.Key.Text[クラス始点..外クラス.OpenBraceToken.Span.End]+"\n"+頭;
                        末尾+="\n"+new string(' ',外クラス.SpanStart-クラス始点)+"}";
                    }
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
    internal static 計画コード表示 作成(string 名前,string 本文,int 開始行,IEnumerable<計画コード範囲> 範囲,bool 表示用加工=true){
        var 対応範囲=範囲.ToArray();
        if(!SourceEditor.IsRelationalPath(名前)){
            var 作業=表示用加工?Linq式を読みやすく変換(本文):本文;
            var 整形=CSharpを整形(作業);
            if(表示用加工){
                整形=Global修飾を省略(整形);
                整形=引数をインデント整形(整形);
            }else{
                整形=長い式を改行(整形);
            }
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

    private static string CSharpを整形(string 本文){
        var 整形=DatabaseDesigner.FormatCompactSource(本文).TrimEnd('\n');
        if(整形!=本文.TrimEnd('\n')){return 整形;}
        var options=new CSharpParseOptions(LanguageVersion.CSharp14);
        var wrapper=SyntaxFactory.ParseCompilationUnit("class __PlanCode {\n"+本文+"\n}",options:options);
        if(!wrapper.ContainsDiagnostics&&wrapper.Members is [ClassDeclarationSyntax{Members:[var member]}]){
            return member.WithoutLeadingTrivia().NormalizeWhitespace(eol:"\n").ToFullString().Trim();
        }
        var ブロックか=本文.TrimStart().StartsWith('{');
        var 関数包="class __PlanCode {\nvoid __M() "+(ブロックか?本文:"{\n"+本文+"\n}")+"\n}";
        var 関数木=SyntaxFactory.ParseCompilationUnit(関数包,options:options);
        if(!関数木.ContainsDiagnostics&&関数木.Members is [ClassDeclarationSyntax{Members:[MethodDeclarationSyntax{Body:{} body}]}]){
            var 整形本体=body.NormalizeWhitespace(eol:"\n").ToFullString();
            if(ブロックか){return 左詰め(整形本体,4);}
            var 行一覧=整形本体.Split('\n');
            if(行一覧.Length>=2){
                var 内側=string.Join('\n',行一覧.Skip(1).Take(行一覧.Length-2));
                return 左詰め(内側,8);
            }
        }
        return 整形;

        static string 左詰め(string 値,int 最大空白){
            var 行=値.Split('\n');
            var 最小=行.Where(static s=>!string.IsNullOrWhiteSpace(s))
                .Select(static s=>s.TakeWhile(static c=>c==' ').Count())
                .DefaultIfEmpty(0).Min();
            var 削る=Math.Min(最小,最大空白);
            return 削る==0?値.TrimEnd():string.Join('\n',行.Select(s=>s.Length>=削る?s[削る..]:s.TrimStart())).TrimEnd();
        }
    }

    internal static string Global修飾を省略(string 本文){
        if(!本文.Contains("global::",StringComparison.Ordinal)){return 本文;}
        var options=new CSharpParseOptions(LanguageVersion.CSharp14);
        var 構文=SyntaxFactory.ParseCompilationUnit(本文,options:options);
        var 衝突候補=new HashSet<string>(StringComparer.Ordinal);
        foreach(var 語 in 構文.DescendantTokens()){
            if(!語.IsKind(SyntaxKind.IdentifierToken)){continue;}
            if(語.Parent is ParameterSyntax or VariableDeclaratorSyntax or TypeParameterSyntax or ForEachStatementSyntax or SingleVariableDesignationSyntax){
                衝突候補.Add(語.ValueText);
            }
        }
        var 置換対象=構文.DescendantNodes().OfType<AliasQualifiedNameSyntax>()
            .Where(alias=>alias.Alias.Identifier.ValueText=="global"&&!衝突候補.Contains(FirstIdentifier(alias.Name)))
            .ToArray();
        if(置換対象.Length==0){return 本文;}
        return 構文.ReplaceNodes(置換対象,static(orig,_)=>orig.Name.WithTriviaFrom(orig)).ToFullString();

        static string FirstIdentifier(SimpleNameSyntax name)=>name.Identifier.ValueText;
    }

    internal static string Extension内部を書き換える(string 外枠コード,string 段階コード){
        var options=new CSharpParseOptions(LanguageVersion.CSharp14);
        var 外枠木=SyntaxFactory.ParseCompilationUnit(外枠コード,options:options);
        var 拡張ブロック=外枠木.DescendantNodes().OfType<ExtensionBlockDeclarationSyntax>().FirstOrDefault();
        var 対象メンバー=拡張ブロック?.Members.FirstOrDefault(m=>m is PropertyDeclarationSyntax or MethodDeclarationSyntax)
            ??外枠木.DescendantNodes().OfType<MemberDeclarationSyntax>()
                .FirstOrDefault(m=>m is PropertyDeclarationSyntax or MethodDeclarationSyntax&&m.Parent is BaseTypeDeclarationSyntax);
        if(対象メンバー is null){return 段階コード;}
        var 段階ブロック=段階コード.Trim();
        var 外枠引数名=拡張ブロック?.ParameterList?.Parameters.FirstOrDefault()?.Identifier.ValueText;
        // 段階コードが単独の return 式なら、=> 式本体として簡潔に表示する。
        ExpressionSyntax? 式=null;
        BlockSyntax? ブロック=null;
        var 補助宣言="";
        var 宣言木=SyntaxFactory.ParseCompilationUnit(段階ブロック,options:options);
        if(!宣言木.ContainsDiagnostics&&宣言木.Members.Count>0){
            if(宣言木.Members[0] is MethodDeclarationSyntax m){
                ブロック=m.Body;
                if(m.ExpressionBody is not null){式=m.ExpressionBody.Expression;}
                if(宣言木.Members.Count>1){
                    補助宣言="\n\n"+string.Join("\n\n",宣言木.Members.Skip(1).Select(static item=>item.WithoutLeadingTrivia().ToFullString().Trim()));
                }
            }else if(宣言木.Members[0] is PropertyDeclarationSyntax p){
                if(p.ExpressionBody is not null){式=p.ExpressionBody.Expression;}
                else{ブロック=p.AccessorList?.Accessors.FirstOrDefault(a=>a.IsKind(SyntaxKind.GetAccessorDeclaration))?.Body;}
            }
        }
        if(式 is null&&ブロック is null){
            var ブロック形式=段階ブロック.StartsWith('{');
            var 関数木=SyntaxFactory.ParseCompilationUnit("class __S { void __M() "+(ブロック形式?段階ブロック:"{\n"+段階ブロック+"\n}")+" }",options:options);
            if(!関数木.ContainsDiagnostics&&関数木.Members is [ClassDeclarationSyntax{Members:[MethodDeclarationSyntax{Body:{} body}]}]){
                if(body.Statements is [ReturnStatementSyntax{Expression:{} expr}]){式=expr;}
                else{ブロック=body;}
            }
        }
        if(式 is null&&ブロック is null){return 段階コード;}
        if(!string.IsNullOrEmpty(外枠引数名)&&外枠引数名!="reader"){
            if(式 is not null){式=(ExpressionSyntax)Reader識別子を統一(式,"reader",外枠引数名);}
            if(ブロック is not null){ブロック=(BlockSyntax)Reader識別子を統一(ブロック,"reader",外枠引数名);}
        }
        MemberDeclarationSyntax 置換後;
        if(対象メンバー is PropertyDeclarationSyntax prop){
            if(式 is not null){
                置換後=prop.WithAccessorList(null).WithExpressionBody(SyntaxFactory.ArrowExpressionClause(式))
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            }else{
                var getAcc=SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration,ブロック!);
                置換後=prop.WithExpressionBody(null).WithSemicolonToken(default)
                    .WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.SingletonList(getAcc)));
            }
        }else{
            var method=(MethodDeclarationSyntax)対象メンバー;
            if(式 is not null){
                置換後=method.WithBody(null).WithExpressionBody(SyntaxFactory.ArrowExpressionClause(式))
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            }else{
                置換後=method.WithExpressionBody(null).WithSemicolonToken(default).WithBody(ブロック!);
            }
        }
        var 結果=外枠木.ReplaceNode(対象メンバー,置換後).NormalizeWhitespace(eol:"\n").ToFullString().Trim();
        return 結果+補助宣言;
    }

    private static SyntaxNode Reader識別子を統一(SyntaxNode 根,string 旧名,string 新名){
        foreach(var 語 in 根.DescendantTokens()){
            if(語.IsKind(SyntaxKind.IdentifierToken)&&語.ValueText==旧名&&
                語.Parent is ParameterSyntax or VariableDeclaratorSyntax or ForEachStatementSyntax or SingleVariableDesignationSyntax){
                return 根;
            }
        }
        var 対象=根.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(name=>name.Identifier.ValueText==旧名&&!(name.Parent is MemberAccessExpressionSyntax access&&access.Name==name))
            .ToArray();
        return 対象.Length==0?根:根.ReplaceNodes(対象,(_,node)=>node.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.LeadingTrivia,新名,node.Identifier.TrailingTrivia)));
    }

    private static readonly HashSet<string> 拡張メソッド化対象=new(StringComparer.Ordinal){
        "Where","Select","SelectMany","Distinct","DistinctBy","OrderBy","OrderByDescending","ThenBy","ThenByDescending",
        "GroupBy","Join","GroupJoin","Take","TakeWhile","Skip","SkipWhile","Any","All","Contains","Count","LongCount",
        "Sum","Average","Min","MinBy","Max","MaxBy","First","FirstOrDefault","Last","LastOrDefault","Single","SingleOrDefault",
        "ElementAt","ElementAtOrDefault","Aggregate","ToArray","ToList","ToHashSet","ToDictionary","ToLookup",
        "Union","Intersect","Except","Concat","Zip","Reverse","DefaultIfEmpty","AsEnumerable"
    };

    private static string Linq式を読みやすく変換(string 本文){
        if(!本文.Contains("Enumerable.",StringComparison.Ordinal)&&!本文.Contains("IEnumerable<",StringComparison.Ordinal)&&
            !本文.Contains("Seamless.Collections.ISet<",StringComparison.Ordinal)){
            return 本文;
        }
        var options=new CSharpParseOptions(LanguageVersion.CSharp14);
        var 構文=SyntaxFactory.ParseCompilationUnit(本文,options:options);
        if(!構文.ContainsDiagnostics&&構文.Members.Count>0){
            var 変換後=new 表示用Linq変換器().Visit(構文).ToFullString();
            return 変換後;
        }
        var ブロックか=本文.TrimStart().StartsWith('{');
        var 関数包="class __PlanCode {\nvoid __M() "+(ブロックか?本文:"{\n"+本文+"\n}")+"\n}";
        var 関数木=SyntaxFactory.ParseCompilationUnit(関数包,options:options);
        if(!関数木.ContainsDiagnostics&&関数木.Members is [ClassDeclarationSyntax{Members:[MethodDeclarationSyntax{Body:{} body}]}]){
            var 変換本体=(BlockSyntax)new 表示用Linq変換器().Visit(body)!;
            if(ブロックか){return 変換本体.NormalizeWhitespace(eol:"\n").ToFullString().Trim();}
            return string.Join('\n',変換本体.Statements.Select(static s=>s.ToFullString().Trim()));
        }
        return 本文;
    }

    private sealed class 表示用Linq変換器:CSharpSyntaxRewriter{
        public override SyntaxNode? VisitCastExpression(CastExpressionSyntax node){
            var updated=(CastExpressionSyntax)base.VisitCastExpression(node)!;
            var typeName=updated.Type.ToString().Replace("global::","",StringComparison.Ordinal);
            if(typeName.StartsWith("System.Collections.Generic.IEnumerable<",StringComparison.Ordinal)||
                typeName.StartsWith("IEnumerable<",StringComparison.Ordinal)||
                typeName.StartsWith("System.Linq.IOrderedEnumerable<",StringComparison.Ordinal)||
                typeName.StartsWith("IOrderedEnumerable<",StringComparison.Ordinal)||
                typeName.StartsWith("System.Linq.IQueryable<",StringComparison.Ordinal)||
                typeName.StartsWith("IQueryable<",StringComparison.Ordinal)||
                typeName.StartsWith("Seamless.Collections.ISet<",StringComparison.Ordinal)){
                return UnwrapParentheses(updated.Expression).WithTriviaFrom(updated);
            }
            return updated;
        }
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node){
            var updated=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if(updated.Expression is MemberAccessExpressionSyntax access&&updated.ArgumentList.Arguments.Count>=1){
                var methodName=access.Name.Identifier.ValueText;
                var owner=access.Expression.ToString().Replace("global::","",StringComparison.Ordinal);
                if(拡張メソッド化対象.Contains(methodName)&&
                    owner is "System.Linq.Enumerable" or "Enumerable" or "Seamless.Linq.Enumerable" or "Seamless.Linq.Set" or "Seamless.Collections.Set"){
                    var receiver=UnwrapParentheses(updated.ArgumentList.Arguments[0].Expression);
                    if(receiver is BinaryExpressionSyntax or ConditionalExpressionSyntax or CastExpressionSyntax or LambdaExpressionSyntax or AssignmentExpressionSyntax){
                        receiver=SyntaxFactory.ParenthesizedExpression(receiver);
                    }
                    var rest=updated.ArgumentList.Arguments.Skip(1).ToArray();
                    var member=SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,receiver.WithoutTrivia(),SyntaxFactory.IdentifierName(methodName));
                    return SyntaxFactory.InvocationExpression(member,SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(rest))).WithTriviaFrom(updated);
                }
            }
            return updated;
        }
        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node){
            var updated=(SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
            return updated.ExpressionBody is ParenthesizedExpressionSyntax p?updated.WithExpressionBody(UnwrapParentheses(p)):updated;
        }
        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node){
            var updated=(ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
            return updated.ExpressionBody is ParenthesizedExpressionSyntax p?updated.WithExpressionBody(UnwrapParentheses(p)):updated;
        }
        public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node){
            var updated=(ReturnStatementSyntax)base.VisitReturnStatement(node)!;
            return updated.Expression is ParenthesizedExpressionSyntax p?updated.WithExpression(UnwrapParentheses(p)):updated;
        }
        public override SyntaxNode? VisitArrowExpressionClause(ArrowExpressionClauseSyntax node){
            var updated=(ArrowExpressionClauseSyntax)base.VisitArrowExpressionClause(node)!;
            return updated.Expression is ParenthesizedExpressionSyntax p?updated.WithExpression(UnwrapParentheses(p)):updated;
        }
        private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expr){
            while(expr is ParenthesizedExpressionSyntax p){expr=p.Expression;}
            return expr;
        }
    }

    private static string 引数をインデント整形(string 本文){
        var options=new CSharpParseOptions(LanguageVersion.CSharp14);
        var 構文=SyntaxFactory.ParseCompilationUnit(本文,options:options);
        if(!構文.ContainsDiagnostics&&構文.Members.Count>0){
            var 整形=new 引数インデント整形器(0).Visit(構文);
            return 整形.ToFullString().TrimEnd();
        }
        var ブロックか=本文.TrimStart().StartsWith('{');
        var 関数包="class __PlanCode {\nvoid __M() "+(ブロックか?本文:"{\n"+本文+"\n}")+"\n}";
        var 関数木=SyntaxFactory.ParseCompilationUnit(関数包,options:options);
        if(!関数木.ContainsDiagnostics&&関数木.Members is [ClassDeclarationSyntax{Members:[MethodDeclarationSyntax{Body:{} body}]}]){
            var 変換本体=(BlockSyntax)new 引数インデント整形器(ブロックか?0:-8).Visit(body)!;
            var テキスト=変換本体.ToFullString().TrimEnd();
            if(ブロックか){return テキスト;}
            var 行一覧=テキスト.Split('\n');
            if(行一覧.Length>=2){return string.Join('\n',行一覧.Skip(1).Take(行一覧.Length-2)).TrimEnd();}
        }
        return 長い式を改行(本文);
    }

    private sealed class 引数インデント整形器(int 初期字下げ):CSharpSyntaxRewriter{
        private int 現在字下げ(SyntaxNode node){
            var 深さ=初期字下げ;
            foreach(var 祖先 in node.Ancestors()){
                if(祖先 is BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax or ExtensionBlockDeclarationSyntax or AccessorDeclarationSyntax or BlockSyntax){
                    深さ+=4;
                }else if(祖先 is MethodDeclarationSyntax or PropertyDeclarationSyntax && 祖先.Parent is ExtensionBlockDeclarationSyntax or BaseTypeDeclarationSyntax){
                    // メンバー宣言自体は既定インデント済み。アロー式本体だけ1段下げる。
                }
            }
            return Math.Max(0,深さ);
        }
        private static int 引数ネスト深さ(SyntaxNode node){
            var 深さ=0;
            foreach(var 祖先 in node.Ancestors()){
                if(祖先 is ArgumentSyntax){深さ+=4;}
                else if(祖先 is ArrowExpressionClauseSyntax arrow && arrow.Parent is PropertyDeclarationSyntax or MethodDeclarationSyntax){深さ+=4;}
                else if(祖先 is MemberAccessExpressionSyntax{Parent:InvocationExpressionSyntax}){
                    // チェーンの折り返し分
                }
            }
            return 深さ;
        }
        private int 基準字下げ(SyntaxNode node)=>this.現在字下げ(node)+引数ネスト深さ(node)+チェーン字下げ(node);
        private static int チェーン字下げ(SyntaxNode node){
            foreach(var 祖先 in node.AncestorsAndSelf()){
                if(祖先 is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access}&&
                    (access.Expression is InvocationExpressionSyntax||チェーン数(access.Expression)>=1)){
                    return 4;
                }
                if(祖先 is ArgumentSyntax or ArrowExpressionClauseSyntax or StatementSyntax){break;}
            }
            return 0;
        }
        private static int チェーン数(ExpressionSyntax expr){
            var c=0;
            while(expr is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access}){
                c++;expr=access.Expression;
            }
            return c;
        }
        public override SyntaxNode? VisitArrowExpressionClause(ArrowExpressionClauseSyntax node){
            var updated=(ArrowExpressionClauseSyntax)base.VisitArrowExpressionClause(node)!;
            if(updated.Parent is PropertyDeclarationSyntax or MethodDeclarationSyntax){
                var 式文字列=updated.Expression.ToFullString();
                if(式文字列.Contains('\n')||式文字列.Length>55){
                    var 字下げ=this.現在字下げ(node)+4;
                    var ws=SyntaxFactory.Whitespace("\n"+new string(' ',字下げ));
                    return updated.WithExpression(updated.Expression.WithLeadingTrivia(ws));
                }
            }
            return updated;
        }
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node){
            var updated=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if(updated.Expression is MemberAccessExpressionSyntax access){
                var チェーン先=access.Expression is InvocationExpressionSyntax;
                var 後続チェーンあり=node.Parent is MemberAccessExpressionSyntax{Parent:InvocationExpressionSyntax};
                var 全長=updated.ToFullString().Length;
                if(チェーン先||((後続チェーンあり||全長>65)&&access.Expression is MemberAccessExpressionSyntax&&access.Name.Identifier.ValueText is not ("ToString" or "GetValueOrDefault")&&拡張メソッド化対象.Contains(access.Name.Identifier.ValueText))){
                    var 字下げ=this.現在字下げ(node)+引数ネスト深さ(node)+4;
                    var 改行=SyntaxFactory.Whitespace("\n"+new string(' ',字下げ));
                    updated=updated.WithExpression(access.WithOperatorToken(access.OperatorToken.WithLeadingTrivia(改行)));
                }
            }
            return updated.WithArgumentList(FormatArguments(updated.ArgumentList,this.基準字下げ(node)));
        }
        public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node){
            var updated=(ObjectCreationExpressionSyntax)base.VisitObjectCreationExpression(node)!;
            return updated.ArgumentList is not null
                ?updated.WithArgumentList(FormatArguments(updated.ArgumentList,this.基準字下げ(node)))
                :updated;
        }
        public override SyntaxNode? VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node){
            var updated=(ImplicitObjectCreationExpressionSyntax)base.VisitImplicitObjectCreationExpression(node)!;
            return updated.ArgumentList is not null
                ?updated.WithArgumentList(FormatArguments(updated.ArgumentList,this.基準字下げ(node)))
                :updated;
        }
        private static ArgumentListSyntax FormatArguments(ArgumentListSyntax list,int baseIndent){
            if(list.Arguments.Count==0){return list;}
            var raw=list.ToFullString();
            var hasNested=list.Arguments.Any(static a=>a.DescendantNodes().Any(static n=>n is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax));
            if(!raw.Contains('\n')&&raw.Length<=52&&!(list.Arguments.Count>=2&&hasNested)&&!(list.Arguments.Count>=3&&raw.Length>35)){
                return list;
            }
            var innerIndent=SyntaxFactory.Whitespace("\n"+new string(' ',baseIndent+4));
            var closeIndent=SyntaxFactory.Whitespace("\n"+new string(' ',baseIndent));
            var args=list.Arguments;
            var newArgs=new List<SyntaxNodeOrToken>(args.Count*2-1);
            for(var i=0;i<args.Count;i++){
                var arg=args[i].WithLeadingTrivia(innerIndent);
                newArgs.Add(arg);
                if(i<args.Count-1){
                    newArgs.Add(args.GetSeparator(i).WithTrailingTrivia(SyntaxTriviaList.Empty));
                }
            }
            return list
                .WithOpenParenToken(list.OpenParenToken.WithTrailingTrivia(SyntaxTriviaList.Empty))
                .WithArguments(SyntaxFactory.SeparatedList<ArgumentSyntax>(newArgs))
                .WithCloseParenToken(list.CloseParenToken.WithLeadingTrivia(closeIndent));
        }
    }
}
