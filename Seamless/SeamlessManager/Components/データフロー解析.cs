using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.Management.Components;

internal static class データフロー解析{
    internal sealed record 位置(string パス,int 開始,int 長さ,string? 添字式=null);
    internal sealed record 接続(位置 元,位置 先,bool 参照か,bool 候補か,string? 理由=null,string? 呼出しID=null,bool 呼出し入口か=false,bool 代入か=false);
    private sealed record 入力値(位置? 接続点,位置? 起点,string? 理由=null,object? 格納先=null);
    private sealed record フィールド(位置? 参照元,IFieldSymbol 記号);
    private sealed record 要素(位置 参照元,object 添字);
    private sealed record 別名(ISymbol 記号);
    private static readonly 入力値 不明=new(null,null);

    internal static 接続[] 読む(SourceSnapshot ソース,CancellationToken 取消){
        var 設定=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:ソース.Defines??[]);
        var ファイル一覧=ソース.Files.Select(ファイル=>CSharpSyntaxTree.ParseText(ファイル.Text.ReplaceLineEndings("\n"),設定,ファイル.Path,cancellationToken:取消)).ToArray();
        var コンパイル=CSharpCompilation.Create("EditorDataFlow",ファイル一覧,SourceEditor.PlatformReferences(),
            new(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true));
        var 結果=new HashSet<接続>();
        foreach(var ファイル in ファイル一覧){
            var モデル=コンパイル.GetSemanticModel(ファイル);
            foreach(var 宣言 in ファイル.GetRoot(取消).DescendantNodes().Where(節=>節 is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax)){
                取消.ThrowIfCancellationRequested();
                if(宣言.ContainsDiagnostics){continue;}
                var グラフ=ControlFlowGraph.Create(宣言,モデル,取消);
                if(グラフ is null){continue;}
                var 初期=new 状態();
                if(モデル.GetDeclaredSymbol(宣言,取消) is IMethodSymbol メソッド){
                    foreach(var 引数 in メソッド.Parameters){
                        if(引数.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(取消) is not ParameterSyntax 構文){continue;}
                        var 点=地点(構文.Identifier);
                        初期[引数]=[new(点,点)];
                    }
                }
                グラフを読む(グラフ,初期,結果,取消);
            }
        }
        return 結果.ToArray();
    }

    private sealed class 記号比較:IEqualityComparer<object>{
        public new bool Equals(object? 左,object? 右){
            if(左 is ISymbol 左記号&&右 is ISymbol 右記号){return SymbolEqualityComparer.Default.Equals(左記号,右記号);}
            return object.Equals(左,右);
        }
        public int GetHashCode(object 値){
            if(値 is ISymbol 記号){return SymbolEqualityComparer.Default.GetHashCode(記号);}
            return 値.GetHashCode();
        }
    }
    private static readonly 記号比較 比較=new();
    private sealed class 状態:Dictionary<object,HashSet<入力値>>{
        internal 状態():base(比較){}
        internal 状態 複製(){
            var 複製=new 状態();
            foreach(var (記号,値) in this){複製.Add(記号,値);}
            return 複製;
        }
        internal bool 同じか(状態 他)=>this.Count==他.Count&&this.All(組=>他.TryGetValue(組.Key,out var 値)&&組.Value.SetEquals(値));
    }

    private static void グラフを読む(ControlFlowGraph グラフ,状態 初期,HashSet<接続> 結果,CancellationToken 取消){
        var 出口=new 状態?[グラフ.Blocks.Length];
        var 入口=new 状態?[出口.Length];
        var 作業=new Queue<BasicBlock>();
        var 待機=new HashSet<int>();
        作業.Enqueue(グラフ.Blocks[0]);待機.Add(0);
        while(作業.TryDequeue(out var 区画)){
            取消.ThrowIfCancellationRequested();
            待機.Remove(区画.Ordinal);
            var 直前=区画.Predecessors.Select(枝=>出口[枝.Source.Ordinal]).OfType<状態>().ToArray();
            if(直前.Length==0&&区画.Kind!=BasicBlockKind.Entry){continue;}
            var 状態=初期;
            if(区画.Kind!=BasicBlockKind.Entry){
                状態=new 状態();
                foreach(var 記号 in 直前.SelectMany(値=>値.Keys).Distinct(比較)){
                    var 統合=new HashSet<入力値>();
                    foreach(var 前 in 直前){
                        if(前.TryGetValue(記号,out var 値)){統合.UnionWith(値);}else{統合.Add(不明);}
                    }
                    状態.Add(記号,統合);
                }
            }
            入口[区画.Ordinal]=状態;
            var 後=状態.複製();
            区画を読む(区画,後,null);
            if(出口[区画.Ordinal] is{} 旧&&旧.同じか(後)){continue;}
            出口[区画.Ordinal]=後;
            foreach(var 枝 in new[]{区画.FallThroughSuccessor,区画.ConditionalSuccessor}){
                if(枝?.Destination is{} 次&&次.IsReachable&&待機.Add(次.Ordinal)){作業.Enqueue(次);}
            }
        }
        foreach(var 区画 in グラフ.Blocks){
            取消.ThrowIfCancellationRequested();
            if(入口[区画.Ordinal] is{} 前){区画を読む(区画,前.複製(),結果);}
        }
    }

    private static void 区画を読む(BasicBlock 区画,状態 状態,HashSet<接続>? 結果){
        foreach(var 操作 in 区画.Operations){読む操作(操作,状態,結果);}
        if(区画.BranchValue is{} 分岐値){読む操作(分岐値,状態,結果);}
    }

    private static ISymbol? 記号(IOperation 操作)=>操作 switch{
        ILocalReferenceOperation 局所=>局所.Local,
        IParameterReferenceOperation 引数=>引数.Parameter,
        _=>null
    };
    private static 位置 地点(SyntaxToken トークン)=>new(トークン.SyntaxTree!.FilePath,トークン.SpanStart,トークン.Span.Length);
    private static 位置 地点(IOperation 操作){
        var 構文=操作.Syntax;
        if(構文 is VariableDeclaratorSyntax 宣言){return 地点(宣言.Identifier);}
        if(構文 is AssignmentExpressionSyntax 代入&&記号(操作) is not null){構文=代入.Left;}
        if(構文 is ElementAccessExpressionSyntax 要素&&要素.ArgumentList.Arguments.Count==1){
            return new(構文.SyntaxTree.FilePath,構文.SpanStart,構文.Span.Length,要素.ArgumentList.Arguments[0].Expression.ToString());
        }
        return new(構文.SyntaxTree.FilePath,構文.SpanStart,構文.Span.Length);
    }
    private static void 引く(HashSet<接続>? 結果,位置? 元,位置 先,ITypeSymbol? 型,bool 候補か,string? 理由=null,bool 格納参照か=false,string? 呼出しID=null,bool 呼出し入口か=false,bool 代入か=false){
        if(結果 is not null&&元 is not null&&元!=先&&元.長さ>0&&先.長さ>0){結果.Add(new(元,先,格納参照か||型?.IsReferenceType==true,候補か,理由,呼出しID,呼出し入口か,代入か));}
    }
    private static object? 格納場所(IOperation 操作,状態 状態,HashSet<接続>? 結果){
        if(記号(操作) is{} 記号値){
            if(状態.TryGetValue(new 別名(記号値),out var 別名候補)){
                foreach(var 候補 in 別名候補){引く(結果,候補.接続点,地点(操作),null,別名候補.Count>1,格納参照か:true);}
                if(別名候補.Count==1){return 別名候補.First().格納先;}
                return null;
            }
            return 記号値;
        }
        if(操作 is IFlowCaptureReferenceOperation 保存){return 保存.Id;}
        if(操作 is IFieldReferenceOperation 参照){
            if(参照.Instance is null||参照.Instance is IInstanceReferenceOperation){return new フィールド(null,参照.Field);}
            if(参照.Instance.Type?.IsReferenceType==true&&読む操作(参照.Instance,状態,結果).起点 is{} 起点){
                return new フィールド(起点,参照.Field);
            }
        }
        if(操作 is IArrayElementReferenceOperation 配列&&配列.Indices.Length==1){
            var 配列値=読む操作(配列.ArrayReference,状態,結果);
            var 添字値=読む操作(配列.Indices[0],状態,結果);
            var 定数=配列.Indices[0].ConstantValue;
            object? 添字=null;
            if(定数.HasValue){添字=定数.Value;}
            添字??=添字値.起点;
            if(配列値.起点 is{} 元&&添字 is not null){return new 要素(元,添字);}
        }
        return null;
    }
    private static bool 一致し得るか(要素 左,要素 右)=>左.参照元==右.参照元
        &&(左.添字 is 位置||右.添字 is 位置||Equals(左.添字,右.添字));
    private static string? 添字の比較(位置? 左,位置? 右,string 演算){
        if(左?.添字式 is not{} 左添字||右?.添字式 is not{} 右添字||左添字==右添字){return null;}
        return 左添字+" "+演算+" "+右添字;
    }
    private static 入力値 格納値を読む(IOperation 操作,object 格納,状態 状態,HashSet<接続>? 結果){
        var 点=地点(操作);
        if(!状態.TryGetValue(格納,out var 値)){
            if(格納 is 要素 配列){
                foreach(var (候補,保管値) in 状態){
                    if(候補 is not 要素 要素候補||!一致し得るか(配列,要素候補)){continue;}
                    foreach(var 元 in 保管値){
                        var 条件=添字の比較(元.接続点,点,"==");
                        引く(結果,元.接続点,点,操作.Type,true,条件 is null?"添字が一致するとき、同じ要素を読み取ります。":条件+" のとき、同じ要素を読み取ります。");
                    }
                }
            }else if(格納 is not フィールド){return 不明;}
            状態[格納]=[new(点,点)];
            return new(点,点);
        }
        var 起点=値.Select(候補=>候補.起点).Distinct().ToArray();
        foreach(var 元 in 値){引く(結果,元.接続点,点,操作.Type,起点.Length>1,元.理由);}
        if(起点.Length==1){return new(点,起点[0]);}
        return new(点,点);
    }
    private static void 書き込む(状態 状態,object 格納,入力値 値){
        if(格納 is 要素 書込先){
            foreach(var 候補 in 状態.Keys.OfType<要素>().Where(別=>別!=書込先&&一致し得るか(書込先,別)).ToArray()){
                var 候補値=new HashSet<入力値>();
                string? 一致=null,不一致=null;
                foreach(var 元 in 状態[候補]){
                    一致??=添字の比較(元.接続点,値.接続点,"==");
                    不一致??=添字の比較(元.接続点,値.接続点,"!=");
                    候補値.Add(元 with{理由=不一致 is null?"添字が異なるとき、書き込み前の値が残ります。":不一致+" のとき、書き込み前の値が残ります（添字が異なる場合）。"});
                }
                候補値.Add(値 with{理由=一致 is null?"添字が一致するとき、書き込んだ値が届きます。":一致+" のとき、書き込んだ値が届きます（添字が一致する場合）。"});
                状態[候補]=候補値;
            }
        }
        状態[格納]=[値];
    }
    private static 入力値 読む操作(IOperation 操作,状態 状態,HashSet<接続>? 結果){
        var 点=地点(操作);
        if(操作 is IConversionOperation 変換){
            var 元=読む操作(変換.Operand,状態,結果);
            if(変換.Conversion.IsIdentity||変換.Conversion.IsReference||
                (変換.IsImplicit&&変換.Operand.Type?.SpecialType is SpecialType.System_Int32&&変換.Type?.SpecialType is SpecialType.System_Int64)){
                return 元;
            }
            return new(点,点);
        }
        if(操作 is IParenthesizedOperation 囲み){return 読む操作(囲み.Operand,状態,結果);}
        if(操作 is IFlowCaptureOperation 保存操作){
            var 値=読む操作(保存操作.Value,状態,結果);
            状態[保存操作.Id]=[値];
            return 値;
        }
        if(操作 is ISimpleAssignmentOperation{IsRef:true} 別名代入&&記号(別名代入.Target) is{} 別名対象){
            var 参照先=格納場所(別名代入.Value,状態,結果);
            var 参照位置=地点(別名代入.Value);
            var 別名位置=地点(別名代入.Target);
            if(参照先 is not null){
                if(状態.TryGetValue(参照先,out var 元値)){
                    foreach(var 候補 in 元値){引く(結果,候補.接続点,参照位置,null,元値.Count>1,格納参照か:true);}
                }
                引く(結果,参照位置,別名位置,null,false,格納参照か:true,代入か:true);
                状態[new 別名(別名対象)]=[new(別名位置,参照位置,格納先:参照先)];
            }
            return new(別名位置,参照位置);
        }
        if(操作 is ISimpleAssignmentOperation 代入&&格納場所(代入.Target,状態,結果) is{} 対象){
            var 値=読む操作(代入.Value,状態,結果);
            var 行先=地点(代入.Target);
            引く(結果,値.接続点,行先,代入.Target.Type,false,代入か:true);
            書き込む(状態,対象,new(行先,値.起点??行先));
            return new(行先,値.起点??行先);
        }
        if(操作 is ICompoundAssignmentOperation 複合&&格納場所(複合.Target,状態,結果) is{} 複合対象){
            格納値を読む(複合.Target,複合対象,状態,結果);
            読む操作(複合.Value,状態,結果);
            var 行先=地点(複合.Target);
            var 起点=地点(複合.Value);
            // 演算の結果は左辺に入る。右辺オペランドの読み取り経路とは別に保持する。
            var 演算結果=new 位置(点.パス,起点.開始+起点.長さ,1);
            引く(結果,演算結果,行先,複合.Target.Type,false,代入か:true);
            書き込む(状態,複合対象,new(行先,行先));
            return new(行先,行先);
        }
        if(操作 is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IArrayElementReferenceOperation or IFlowCaptureReferenceOperation){
            if(格納場所(操作,状態,結果) is{} 場所){return 格納値を読む(操作,場所,状態,結果);}
            return 不明;
        }
        if(操作 is IArgumentOperation 引数){
            var 値=読む操作(引数.Value,状態,結果);
            if((引数.Parameter?.RefKind is RefKind.Ref or RefKind.Out)&&格納場所(引数.Value,状態,null) is{} 書込先){
                状態[書込先]=[不明];
            }
            return 値;
        }
        if(操作 is IInvocationOperation 呼出し){
            var 参照元=new HashSet<位置>();
            var 引数一覧=new Dictionary<int,(IArgumentOperation 操作,入力値 値)>();
            if(呼出し.Instance is{} インスタンス){
                var 値=読む操作(インスタンス,状態,結果);
                if(インスタンス.Type?.IsReferenceType==true&&値.起点 is{} 元){参照元.Add(元);}
            }
            foreach(var 引数操作 in 呼出し.Arguments){
                var 値=読む操作(引数操作,状態,結果);
                if(引数操作.Parameter is{} 仮引数&&!引数操作.IsImplicit){引数一覧[仮引数.Ordinal]=(引数操作,値);}
                if(引数操作.Value.Type?.IsReferenceType==true&&値.起点 is{} 元){参照元.Add(元);}
            }
            var 定義=呼出し.TargetMethod.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
            if(定義 is not null&&!定義.ContainsDiagnostics&&!呼出し.TargetMethod.IsVirtual&&!呼出し.TargetMethod.IsAbstract&&呼出し.TargetMethod.ReducedFrom is null){
                var 文=定義.Body?.Statements;
                ExpressionSyntax? 結果式=定義.ExpressionBody?.Expression;
                if(結果式 is null&&文 is{Count:1}&&文.Value[0] is ReturnStatementSyntax 戻る){結果式=戻る.Expression;}
                var ID=点.パス+":"+点.開始;
                foreach(var (番号,(実引数,_)) in 引数一覧){
                    if(番号>=定義.ParameterList.Parameters.Count){continue;}
                    var 仮引数=定義.ParameterList.Parameters[番号];
                    引く(結果,地点(実引数.Value),地点(仮引数.Identifier),実引数.Value.Type,false,呼出しID:ID,呼出し入口か:true);
                }
                if(!呼出し.TargetMethod.ReturnsVoid&&!呼出し.TargetMethod.IsAsync&&!呼出し.TargetMethod.ReturnsByRef&&!呼出し.TargetMethod.ReturnsByRefReadonly){
                    ExpressionSyntax[] 戻り式;
                    if(結果式 is not null){戻り式=[結果式];}
                    else{
                        戻り式=定義.Body?.DescendantNodes(節=>節 is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                            .OfType<ReturnStatementSyntax>().Select(戻る文=>戻る文.Expression).OfType<ExpressionSyntax>().ToArray()??[];
                    }
                    foreach(var 式 in 戻り式){
                        var 範囲=式.Span;
                        引く(結果,new(式.SyntaxTree.FilePath,範囲.Start,範囲.Length),点,操作.Type,戻り式.Length>1,呼出しID:ID);
                    }
                    if(結果式 is IdentifierNameSyntax 名前){
                        var 仮引数=呼出し.TargetMethod.Parameters.FirstOrDefault(項目=>項目.Name==名前.Identifier.ValueText&&項目.RefKind==RefKind.None);
                        if(仮引数 is not null&&引数一覧.TryGetValue(仮引数.Ordinal,out var 対応)&&
                           SymbolEqualityComparer.Default.Equals(仮引数.Type,呼出し.TargetMethod.ReturnType)){return new(点,対応.値.起点);}
                    }
                }
            }
            foreach(var 格納 in 状態.Keys.Where(キー=>キー is 要素 要素値&&参照元.Contains(要素値.参照元)||
                キー is フィールド{参照元:{} 元}&&参照元.Contains(元)).ToArray()){
                var 候補=状態[格納].Select(値=>値 with{理由=呼出し.TargetMethod.Name+" の呼び出しで書き換わる可能性があります。"}).ToHashSet();
                候補.Add(不明);
                状態[格納]=候補;
            }
            return new(点,点);
        }
        if(操作 is IAnonymousFunctionOperation or ILocalFunctionOperation or IFlowAnonymousFunctionOperation){return 不明;}
        foreach(var 子 in 操作.ChildOperations){読む操作(子,状態,結果);}
        if(操作.Kind==OperationKind.Invalid||操作.Type?.TypeKind==TypeKind.Error){return 不明;}
        return new(点,点);
    }
}
