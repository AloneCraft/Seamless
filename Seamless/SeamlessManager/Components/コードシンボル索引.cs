using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management.Components;

internal sealed class コードシンボル索引{
    internal readonly record struct 範囲(int From,int To);
    internal readonly record struct 宣言位置(string パス,範囲 位置);
    internal readonly record struct 選択(範囲 現在,範囲[] 参照,宣言位置? 宣言);
    private readonly 範囲[][] 参照;
    private readonly 宣言位置?[] 宣言;
    private readonly (範囲 位置,int グループ)[] 識別子;

    internal コードシンボル索引(CSharpCompilation compilation,string path,CancellationToken 取消){
        var ファイル=compilation.SyntaxTrees.FirstOrDefault(tree=>tree.FilePath==path);
        if(ファイル is null){this.参照=[];this.宣言=[];this.識別子=[];return;}
        var モデル=compilation.GetSemanticModel(ファイル);
        var グループ=new Dictionary<ISymbol,int>(SymbolEqualityComparer.Default);
        var 範囲一覧=new List<List<範囲>>();
        var 宣言一覧=new List<宣言位置?>();
        var 名前一覧=new List<(範囲,int)>();
        foreach(var 名前 in ファイル.GetRoot(取消).DescendantTokens()){
            取消.ThrowIfCancellationRequested();
            if(!名前.IsKind(SyntaxKind.IdentifierToken)||名前.Parent is not{} 構文){continue;}
            var 記号=構文 switch{
                IdentifierNameSyntax 識別子 when 型推論のVarか(識別子)=>null,
                SimpleNameSyntax 使用=>モデル.GetSymbolInfo(使用,取消).Symbol,
                VariableDeclaratorSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                ForEachStatementSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                CatchDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                SingleVariableDesignationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                ParameterSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                TypeParameterSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                MethodDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                LocalFunctionStatementSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                PropertyDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                EventDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                BaseTypeDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                EnumMemberDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                DelegateDeclarationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                FromClauseSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                LetClauseSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                JoinClauseSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                JoinIntoClauseSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                QueryContinuationSyntax 宣言 when 宣言.Identifier==名前=>モデル.GetDeclaredSymbol(宣言,取消),
                _=>null
            };
            if(記号 is null||記号.Kind is SymbolKind.ErrorType or SymbolKind.Namespace){continue;}
            if(記号 is IMethodSymbol メソッド){記号=メソッド.ReducedFrom??メソッド;}
            記号=記号.OriginalDefinition;
            if(!グループ.TryGetValue(記号,out var 番号)){
                番号=範囲一覧.Count;グループ.Add(記号,番号);範囲一覧.Add([]);
                var 場所=記号.Locations.FirstOrDefault(候補=>候補.SourceTree==ファイル)
                    ??記号.Locations.FirstOrDefault(候補=>候補.IsInSource);
                宣言位置? 対象=null;
                if(場所?.SourceTree is{} 宣言ファイル){
                    対象=new(宣言ファイル.FilePath,new(場所.SourceSpan.Start,場所.SourceSpan.End));
                }
                宣言一覧.Add(対象);
            }
            var 範囲=new 範囲(名前.SpanStart,名前.Span.End);
            範囲一覧[番号].Add(範囲);
            名前一覧.Add((範囲,番号));
        }
        this.識別子=名前一覧.ToArray();
        this.参照=範囲一覧.Select(一覧=>一覧.ToArray()).ToArray();
        this.宣言=宣言一覧.ToArray();
    }

    private static bool 型推論のVarか(IdentifierNameSyntax 名前){
        if(!名前.IsVar||名前.Identifier.Text!="var"){return false;}
        TypeSyntax 型=名前.Parent is RefTypeSyntax 参照型?参照型:名前;
        return 型.Parent switch{
            VariableDeclarationSyntax 宣言=>宣言.Type==型,
            ForEachStatementSyntax 宣言=>宣言.Type==型,
            DeclarationExpressionSyntax 宣言=>宣言.Type==型,
            _=>false
        };
    }

    internal 選択? 選ぶ(int 位置){
        var 左=0;var 右=this.識別子.Length;
        while(左<右){
            var 中央=左+(右-左)/2;
            if(this.識別子[中央].位置.To<=位置){左=中央+1;}
            else{右=中央;}
        }
        if(左==this.識別子.Length||this.識別子[左].位置.From>位置){return null;}
        var (現在,グループ)=this.識別子[左];
        return new(現在,this.参照[グループ],this.宣言[グループ]);
    }

    internal static SourceSnapshot 改行をそろえる(SourceSnapshot source){
        SourceFile[]? files=null;
        for(var i=0;i<source.Files.Length;i++){
            var file=source.Files[i];
            var text=file.Text.ReplaceLineEndings("\n");
            if(ReferenceEquals(text,file.Text)){continue;}
            files??=source.Files.ToArray();
            files[i]=file with{Text=text};
        }
        return files is null?source:source with{Files=files};
    }

    internal static CSharpCompilation コンパイル(SourceSnapshot source,CancellationToken 取消)=>
        CSharpCompilation.Create("EditorSymbols",source.Files.Where(SourceEditor.IsCSharp).Select(file=>
            CSharpSyntaxTree.ParseText(file.Text,new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]),
                file.Path,cancellationToken:取消)),SourceEditor.PlatformReferences(),new(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true));
}

internal sealed class コードシンボル解析:IDisposable{
    private (SourceSnapshot? 元,string パス,string 本文,Func<SourceSnapshot,CancellationToken,CSharpCompilation> コンパイル)? 入力;
    private SourceSnapshot? 固定;
    private CancellationTokenSource? 取消;
    private Task<コードシンボル索引>? 構築;

    internal Task<コードシンボル索引> 読む(SourceSnapshot? 元,string パス,string 本文,
        Func<SourceSnapshot?,SourceSnapshot> ソース,Func<SourceSnapshot,CancellationToken,CSharpCompilation> コンパイル){
        var 入力=(元,パス,本文,コンパイル);
        if(this.入力==入力&&this.構築 is{IsFaulted:false,IsCanceled:false} 構築&&this.現在か(構築)){return 構築;}
        this.Dispose();
        this.入力=入力;
        this.固定=元?.Freeze();
        return this.構築=構築する(this.固定,パス,ソース,コンパイル);
    }

    private Task<コードシンボル索引> 構築する(SourceSnapshot? 固定,string パス,
        Func<SourceSnapshot?,SourceSnapshot> ソース,Func<SourceSnapshot,CancellationToken,CSharpCompilation> コンパイル){
        this.取消=new();
        var 取消=this.取消.Token;
        return Task.Run(()=>{
            取消.ThrowIfCancellationRequested();
            var コンパイル済み=コンパイル(コードシンボル索引.改行をそろえる(ソース(固定)),取消);
            return new コードシンボル索引(コンパイル済み,パス,取消);
        },取消);
    }

    internal bool 現在か(Task<コードシンボル索引> 処理)=>ReferenceEquals(this.構築,処理)
        &&(this.入力?.元 is not{} 元||this.固定 is{} 固定&&ソース照合.配列が一致(元,固定));

    public void Dispose(){
        this.取消?.Cancel();
        this.取消?.Dispose();
        this.取消=null;
        this.入力=null;
        this.固定=null;
        this.構築=null;
    }
}
