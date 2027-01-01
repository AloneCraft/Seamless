using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Shared.Database.Generation;
using System.Threading;

namespace Seamless.Database.Generator;

/// <summary>DB操作の並行起動と、外部へのDBアクセス手段の受け渡しを検査する。</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DatabaseAccessPolicyAnalyzer:DiagnosticAnalyzer{
    private const string Category="Seamless.Database.Generator";
    private static readonly DiagnosticDescriptor ParallelAccess=new("SDB009","同じ取引のDB操作を並行起動できません",
        "同じ取引またはロックを使うDB操作は順に実行してください",Category,DiagnosticSeverity.Error,true);
    private static readonly DiagnosticDescriptor ExternalAccess=new("SDB010","外部APIにDBアクセス手段を渡せません",
        "外部APIにはDBへのアクセス手段を持たない取得済みデータを渡してください",Category,DiagnosticSeverity.Error,true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics=>[ParallelAccess,ExternalAccess];

    public override void Initialize(AnalysisContext context){
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeCall,OperationKind.Invocation,OperationKind.ObjectCreation);
        context.RegisterSyntaxNodeAction(AnalyzeBlock,SyntaxKind.Block);
    }

    private static void AnalyzeCall(OperationAnalysisContext context){
        var operation=context.Operation;
        var method=operation is IInvocationOperation call?call.TargetMethod:((IObjectCreationOperation)operation).Constructor;
        if(method is null){return;}
        var arguments=operation is IInvocationOperation invocation?invocation.Arguments:((IObjectCreationOperation)operation).Arguments;
        if(arguments.IsEmpty||IsScheduler(method)||IsDbHandle(method.ContainingType)||method.DeclaringSyntaxReferences.Length!=0){return;}
        if(operation.SemanticModel is not{} model){return;}
        var inspection=new Inspection(model,context.CancellationToken);
        if(method.ContainingType.ToDisplayString()=="System.Threading.Tasks.Parallel"&&method.Name is "For" or "ForEach" or "ForEachAsync"){
            if(arguments.Any(argument=>argument.Parameter?.Type.TypeKind==TypeKind.Delegate&&inspection.ExportsHandle(argument.Value))){
                context.ReportDiagnostic(Diagnostic.Create(ParallelAccess,operation.Syntax.GetLocation()));
            }
            return;
        }
        if(IsParallelJoin(method)){
            var owners=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach(var argument in arguments){
                foreach(var branch in inspection.Branches(argument.Value)){
                    if(Unwrap(branch) is IInvocationOperation factory&&factory.TargetMethod.ContainingType.ToDisplayString()=="System.Threading.Tasks.Task"
                        &&factory.TargetMethod.Name is "FromResult" or "FromException" or "FromCanceled"){continue;}
                    if(inspection.Owners(branch).Any(owner=>!owners.Add(owner))){
                        context.ReportDiagnostic(Diagnostic.Create(ParallelAccess,operation.Syntax.GetLocation()));
                        return;
                    }
                }
            }
            return;
        }
        foreach(var argument in arguments){
            if(IsBuiltInDatabaseInput(context.Compilation,method,argument.Parameter)){continue;}
            if(argument.Parameter?.Name=="predicate"&&operation is IInvocationOperation filter
                &&IsDatabaseSetFilter(context.Compilation,filter,inspection)){continue;}
            if(operation is IInvocationOperation step&&IsSqlQueryStep(context.Compilation,step,argument,context.ContainingSymbol)){continue;}
            if(inspection.ExportsHandle(argument.Value)){
                context.ReportDiagnostic(Diagnostic.Create(ExternalAccess,argument.Syntax.GetLocation()));
            }
        }
    }

    private static bool IsDatabaseSetFilter(Microsoft.CodeAnalysis.Compilation compilation,IInvocationOperation call,Inspection inspection){
        var method=call.TargetMethod.ReducedFrom??call.TargetMethod;
        if(method.Name!="Where"||method.ContainingAssembly.Name!="Runtime"
            ||!SymbolEqualityComparer.Default.Equals(method.ContainingType,compilation.GetTypeByMetadataName("Seamless.Linq.Set"))){return false;}
        // DB の集合を絞り込むときは、同じクエリの述語で副問い合わせを実行できる。
        // この集合を別の API へ渡す場合は、列挙元と述語の両方を通常どおり検査する。
        var source=call.Instance??call.Arguments.FirstOrDefault(argument=>argument.Parameter?.Name=="source")?.Value;
        return source is not null&&inspection.ExportsHandle(source);
    }

    // FROM の無い問い合わせや結合した行の条件・射影・グループと結合のキーでも、副問い合わせで同じ取引の表を読む。
    // 製品の行処理へ直接つながる列挙と、ビュー・表を返す関数の本体がそのまま返す列挙だけを許す。
    // 途中の列挙を変数や別の API へ渡す場合は通常どおり検査する。
    private static bool IsSqlQueryStep(Microsoft.CodeAnalysis.Compilation compilation,IInvocationOperation call,IArgumentOperation argument,ISymbol container){
        if(argument.Parameter?.Type.TypeKind!=TypeKind.Delegate||call.TargetMethod.Name is not ("Where" or "Select" or "SelectMany" or "GroupBy"
            or "Join" or "JoinPairs" or "LeftJoin" or "LeftJoinPairs" or "LeftJoinPairsWithPrimaryKey" or "GroupJoin")){return false;}
        while(IsQueryOperator(compilation,call)){
            IOperation value=call;
            while(value.Parent is IConversionOperation or IParenthesizedOperation||
                value.Parent is IConditionalOperation choice&&(value==choice.WhenTrue||value==choice.WhenFalse)){value=value.Parent;}
            if(value.Parent is IReturnOperation returned){
                if(IsQueryResult(returned,container)){return true;}
                if(FlatteningCall(returned) is not{} flattening){return false;}
                call=flattening;
                continue;
            }
            if(value.Parent is not IArgumentOperation{Parameter:{} parameter} input){return false;}
            if(input.Parent is IObjectCreationOperation{Constructor:{} constructor}){
                return constructor.ContainingAssembly.Name=="Database"&&IsBuiltInDatabaseInput(compilation,constructor,parameter);
            }
            if(input.Parent is not IInvocationOperation consumer){return false;}
            if(consumer.TargetMethod.ContainingAssembly.Name=="Database"){return IsBuiltInDatabaseInput(compilation,consumer.TargetMethod,parameter);}
            // つないだ行と結合した行は、1つ目も2つ目も同じ場所で読む。
            if(parameter.Ordinal!=0&&parameter.Name is not ("second" or "inner")||!IsQueryOperator(compilation,consumer)){return false;}
            // EXISTS と集約はその場で読み終え、列挙を外へ渡さない。
            if(consumer.TargetMethod.Name is "Any" or "Count" or "LongCount" or "Max" or "Min" or "Sum" or "Average"&&!MayDeferRows(consumer.Type)){return true;}
            call=consumer;
        }
        return false;
    }

    // ビュー・表を返す関数の本体が返す行か。読み取りの入口への拡張メンバーで、行の集まりを返すものだけ。ラムダやローカル関数が返す行は含めない。
    private static bool IsQueryResult(IReturnOperation returned,ISymbol container){
        for(IOperation? parent=returned.Parent;parent is not null;parent=parent.Parent){
            if(parent is IAnonymousFunctionOperation or ILocalFunctionOperation){return false;}
        }
        if(container is not IMethodSymbol{ContainingType:{IsExtension:true,ExtensionParameter.Type:{Name:"IReader"} reader}} member||!IsDbHandle(reader)){return false;}
        var type=member.ReturnType;
        if(member.AssociatedSymbol is IPropertySymbol property){type=property.Type;}
        return DatabaseRowCollections.Read(type) is not null;
    }

    // SelectMany の、行ごとに列を作るラムダが返す行。外側の問い合わせが、その場で読んでつなぐ。
    private static IInvocationOperation? FlatteningCall(IReturnOperation returned){
        if(returned.Parent is not IBlockOperation{Parent:IAnonymousFunctionOperation function}){return null;}
        IOperation value=function;
        while(value.Parent is IDelegateCreationOperation or IConversionOperation or IParenthesizedOperation){value=value.Parent;}
        if(value.Parent is IArgumentOperation{Parameter.Name:"selector" or "collectionSelector",Parent:IInvocationOperation{TargetMethod.Name:"SelectMany"} call}){return call;}
        return null;
    }

    private static bool IsQueryOperator(Microsoft.CodeAnalysis.Compilation compilation,IInvocationOperation call){
        var method=call.TargetMethod.ReducedFrom??call.TargetMethod;
        return SymbolEqualityComparer.Default.Equals(method.ContainingType,compilation.GetTypeByMetadataName("System.Linq.Enumerable"))||
            method.ContainingAssembly.Name=="Runtime"&&
            SymbolEqualityComparer.Default.Equals(method.ContainingType,compilation.GetTypeByMetadataName("Seamless.Linq.Set"));
    }

    private static bool IsBuiltInDatabaseInput(Microsoft.CodeAnalysis.Compilation compilation,IMethodSymbol method,IParameterSymbol? parameter){
        if(parameter is null){return false;}
        var definition=method.ReducedFrom??method;
        var type=definition.ContainingType.OriginalDefinition;
        var metadataName=type.ContainingNamespace.ToDisplayString()+"."+type.MetadataName;
        if(!SymbolEqualityComparer.Default.Equals(type,compilation.GetTypeByMetadataName(metadataName))){return false;}
        if(type.ContainingAssembly.Name=="Database"){
            return (metadataName,definition.Name,parameter.Name) is
                ("Seamless.Database.SqlServer.SqlServerDatabaseExporter","ExportAsync" or "WriteRestoreScriptAsync","database") or
                ("Seamless.Database.Transfer.GeneratedDatabaseLoader","Load","database") or
                ("Seamless.Database.Transfer.DatabaseTransferAdapter","ReadRowsAsync","database") or
                // 目録と番号の続きを、その場で読み終える。
                ("Seamless.Database.Transfer.SeamlessCatalogReader","Read","database") or
                ("Seamless.Database.DatabaseQuery","Execute","database") or
                ("Seamless.Database.DatabaseJoinBenchmark","Run" or "Calibrate","database") or
                ("Seamless.Database.ExpandedViewPredicateCalibration","Calibrate","database") or
                ("Seamless.Management.Server.ManagementExecutionContext",".ctor","database") or
                ("Seamless.Database.FullTextSearch","SearchFullText","table") or
                ("Seamless.Database.StoredTableExtensions","GetQueryRows" or "GetGatewayTransactionRows","table") or
                ("Seamless.Database.DatabaseTableDeclaration","GetTable","database") or
                ("Seamless.Database.SqlServer.SqlServerAfterTriggerTables",".ctor","database" or "scope") or
                ("Seamless.Database.SqlServer.SqlServerAfterTriggerTables","Apply","afterMutation") or
                // SQL の行処理は、取引スコープ内の列挙元と射影・再帰処理を受け取る。
                ("Seamless.Database.SqlServer.Functions.AggregateFunctions","Sum" or "Avg" or "Min" or "Max" or "Count" or "StringAgg","values") or
                ("Seamless.Database.SqlServer.Functions.SqlSubquery","Scalar","values") or
                ("Seamless.Database.SqlServer.Functions.SqlCompare","In","comparisons") or
                ("Seamless.Database.SqlServer.Functions.SqlRollup","Group","source") or
                ("Seamless.Database.SqlServer.Functions.SqlTop","Take" or "TakePercent","rows" or "order") or
                ("Seamless.Database.SqlServer.Functions.SqlWindow","Over","rows" or "partition" or "order") or
                ("Seamless.Database.SqlServer.Functions.WindowRow`1","Lag" or "Lead" or "Partition" or "Rows" or "Range","value") or
                ("Seamless.Database.SqlServer.Functions.SqlProjection" or "Seamless.Database.SqlServer.Functions.XmlFunctions","ProjectRows","rows" or "projection") or
                ("Seamless.Database.SqlServer.Functions.SqlRecursiveCte","Project","anchor" or "step" or "project") or
                ("Seamless.Database.SqlServer.Functions.SqlRecursiveCte","CrossJoin","left" or "right") or
                ("Seamless.Database.ResultSet" or "Seamless.Database.ResultSet`1",".ctor","Rows") or
                ("Seamless.Database.ResultSet","Of","rows") or
                // 手続きの窓口は、同じ取引の中でその場で読み終える。読む手段を後へ残さない。
                ("Seamless.Database.IProcedureOutput","Write","result") or
                ("Seamless.Database.IProcedureExecution","Assign","rows" or "result" or "assign") or
                ("Seamless.Database.IProcedureExecution","Insert","rows") or
                ("Seamless.Database.IProcedureExecution","UpdateWhere" or "DeleteWhere","predicate" or "values" or "read" or "output") or
                ("Seamless.Database.MergeTarget`1","Using","source" or "on" or "rowKey" or "sourceKey") or
                ("Seamless.Database.MergeStatement`2","WhenMatched" or "WhenNotMatched" or "WhenNotMatchedBySource","condition") or
                ("Seamless.Database.MergeMatched`2" or "Seamless.Database.MergeNotMatched`2" or "Seamless.Database.MergeNotMatchedBySource`2","Update" or "Insert","values") or
                ("Seamless.Database.SqlServer.Functions.TableVariable`1" or "Seamless.Database.SqlServer.Functions.TemporaryTable`1","Insert" or "UpdateWhere" or "DeleteWhere","rows" or "predicate" or "change") or
                ("Seamless.Linq.SetMergeWithExtensions","MergeRange","outer");
        }
        if(type.ContainingAssembly.Name=="Server"){
            return (metadataName,definition.Name,parameter.Name) is
                ("Seamless.Database.Gateway.Hosting.InProcessDatabaseAdapter",".ctor","database") or
                ("Seamless.Database.Gateway.Hosting.DatabaseRegistry","Register","adapter") or
                ("Seamless.Database.Gateway.Sql.SqlExecutionEngine",".ctor","adapter" or "registry") or
                ("Seamless.Database.Gateway.GatewayServer",".ctor","adapter" or "databases") or
                ("Seamless.Database.Gateway.Http.HttpServer",".ctor","adapter" or "sqlEngine") or
                ("Seamless.Database.Gateway.Tds.TdsServer",".ctor","adapter" or "sqlEngine") or
                ("Seamless.Database.Gateway.Sql.SystemCatalogEmulator","TryCatalog","adapter") or
                ("Seamless.Database.Gateway.Hosting.GatewayGenerationCandidate","Seal","transaction") or
                ("Seamless.Database.Gateway.Hosting.RoutineReceiverLease",".ctor","scope");
        }
        if(type.ContainingAssembly.Name=="Client"&&metadataName=="Seamless.Database.Client.Results.NativeResultExtensions"&&
            definition.Name=="QueryRecordsBufferedAsync"&&parameter is{Ordinal:0,Name:"transaction"}&&
            parameter.Type.ToDisplayString()=="Seamless.Database.Client.NativeTransaction"){return true;}
        if(type.ContainingAssembly.Name=="Runtime"&&(metadataName,definition.Name,parameter.Name) is
            ("Seamless.Transactions.Collections.ITransactionalTable`2" or "Seamless.Transactions.Collections.TransactionalTable`2"
                or "Seamless.Transactions.Collections.VersionedTransactionalTable`2","For","scope") or
            ("Seamless.Transactions.TransactionCoordinator","ConfigureMaintenance","checkpoint") or
            ("Seamless.Transactions.PreparedTransactionJournal","CheckpointAsync","saveAllParticipants")){return true;}
        // 製品の集合演算が読む列挙元だけを許可する。キー選択、結果の射影、既定値は通常の検査に残す。
        if(metadataName=="Seamless.Linq.Set"&&type.ContainingAssembly.Name=="Runtime"&&definition.IsExtensionMethod&&
            definition.OriginalDefinition.Parameters[0].Type is INamedTypeSymbol source&&
            SymbolEqualityComparer.Default.Equals(source.OriginalDefinition,compilation.GetTypeByMetadataName("Seamless.Collections.ISet`1"))&&
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly,source.ContainingAssembly)&&
            (definition.Name,parameter.Ordinal,parameter.Name) is
                ("Distinct" or "DefaultIfEmpty" or "CountBy",0,"source") or
                ("LeftJoin" or "RightJoin",0,"outer") or ("LeftJoin" or "RightJoin",1,"inner") or
                ("IntersectBy" or "ExceptBy",0,"first") or ("IntersectBy" or "ExceptBy",1,"second")){
            return parameter.Ordinal==0||parameter.Type is INamedTypeSymbol second&&
                second.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T;
        }
        // LINQには列挙元を渡せる。引数の位置だけで述語・射影・比較器を許可しない。
        if(metadataName is "System.Linq.Enumerable" or "Seamless.Linq.Enumerable"
            &&parameter.Ordinal==0&&parameter.Name is "source" or "first" or "outer"
            &&parameter.Type is INamedTypeSymbol input&&input.Name is "IEnumerable" or "IOrderedEnumerable"){return true;}
        return (metadataName,definition.Name,parameter.Name) is
            ("System.Linq.Enumerable" or "Seamless.Linq.Enumerable","Join" or "LeftJoin" or "GroupJoin","inner") or
            ("System.Linq.Enumerable","RightJoin","inner") or
            ("System.Linq.Enumerable" or "Seamless.Linq.Enumerable","Union" or "Intersect" or "Except" or "Concat","second") or
            ("Seamless.Linq.Set","Union" or "Intersect" or "Except","first" or "second") or
            ("Seamless.Linq.Set","Distinct","rows") or
            ("Seamless.Linq.Set","Join" or "JoinPairs" or "LeftJoinPairs" or "LeftJoinPairsWithPrimaryKey" or "GroupJoin","outer" or "inner") or
            ("Seamless.Linq.Set","Where" or "Select" or "SelectMany" or "GroupBy","source") or
            // 再帰は基底・変わらない入力・1回分の式を、同じ問い合わせの中で繰り返し読む(読み取りの範囲の外へは渡さない)。
            ("Seamless.Linq.Set","Recursive","seed" or "input" or "step");
    }

    private static void AnalyzeBlock(SyntaxNodeAnalysisContext context){
        var pending=new Dictionary<ILocalSymbol,HashSet<ISymbol>>(SymbolEqualityComparer.Default);
        var detached=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var inspection=new Inspection(context.SemanticModel,context.CancellationToken);
        foreach(var statement in ((BlockSyntax)context.Node).Statements){
            context.CancellationToken.ThrowIfCancellationRequested();
            if(statement is LocalDeclarationStatementSyntax declaration){
                foreach(var variable in declaration.Declaration.Variables){
                    if(variable.Initializer is null||context.SemanticModel.GetDeclaredSymbol(variable,context.CancellationToken) is not ILocalSymbol local
                        ||!IsTask(local.Type)||context.SemanticModel.GetOperation(variable.Initializer.Value,context.CancellationToken) is not{} value
                        ||Unwrap(value) is ILocalReferenceOperation){continue;}
                    var owners=inspection.Owners(value);
                    if(detached.Overlaps(owners)||pending.Values.Any(other=>other.Overlaps(owners))){
                        context.ReportDiagnostic(Diagnostic.Create(ParallelAccess,value.Syntax.GetLocation()));
                    }
                    if(owners.Count!=0){pending[local]=owners;}
                }
            }else if(statement is ExpressionStatementSyntax expression&&context.SemanticModel.GetOperation(expression.Expression,context.CancellationToken) is{} operation){
                var value=Unwrap(operation);
                if(value is ISimpleAssignmentOperation assignment){value=Unwrap(assignment.Value);}
                if(value is IInvocationOperation task&&(IsTask(task.Type)||pending.Count!=0||detached.Count!=0)){
                    var owners=inspection.Owners(task);
                    if(detached.Overlaps(owners)||pending.Values.Any(other=>other.Overlaps(owners))){
                        context.ReportDiagnostic(Diagnostic.Create(ParallelAccess,value.Syntax.GetLocation()));
                    }
                    if(IsTask(task.Type)){
                        if(operation is ISimpleAssignmentOperation{Target:ILocalReferenceOperation assigned}){pending[assigned.Local]=owners;}
                        else{detached.UnionWith(owners);}
                    }
                }
            }
            // 無条件に完了を待ったローカルだけを、次の文の並行判定から外す。
            var waitStatement=statement;
            if(statement is TryStatementSyntax attempt){
                if(attempt.Finally is{} cleanup){
                    var writes=pending.Count==0?null:context.SemanticModel.AnalyzeDataFlow(cleanup.Block)?.WrittenInside;
                    if(writes is{} written&&!cleanup.Block.DescendantNodes().OfType<GotoStatementSyntax>().Any()){
                        foreach(var cleanupStatement in cleanup.Block.Statements){
                            if(AwaitAt(cleanupStatement) is{} cleanupAwait&&context.SemanticModel.GetOperation(cleanupAwait.Expression,context.CancellationToken) is{} cleanupWait&&
                                Unwrap(cleanupWait) is ILocalReferenceOperation completed&&!written.Contains(completed.Local,SymbolEqualityComparer.Default)){
                                pending.Remove(completed.Local);
                            }
                        }
                    }
                    continue;
                }
                if(attempt.Block.Statements.Count==1){waitStatement=attempt.Block.Statements[0];}
            }
            var awaited=AwaitAt(waitStatement);
            if(awaited is not null&&context.SemanticModel.GetOperation(awaited.Expression,context.CancellationToken) is{} wait){
                if(Unwrap(wait) is ILocalReferenceOperation reference){pending.Remove(reference.Local);}
                else if(!ReferenceEquals(waitStatement,statement)){continue;}
                else if(Unwrap(wait) is IInvocationOperation join&&join.TargetMethod.Name=="WhenAll"&&IsParallelJoin(join.TargetMethod)){
                    foreach(var branch in join.Arguments.SelectMany(argument=>inspection.Branches(argument.Value))){
                        if(Unwrap(branch) is ILocalReferenceOperation joined){pending.Remove(joined.Local);}
                    }
                }else if(Unwrap(wait) is IInvocationOperation configured&&configured.TargetMethod.Name is "ConfigureAwait" or "WaitAsync"
                    &&IsTask(configured.Instance?.Type)
                    &&configured.Instance is ILocalReferenceOperation configuredLocal){pending.Remove(configuredLocal.Local);}
                else if(Unwrap(wait) is IInvocationOperation invoked&&!IsParallelJoin(invoked.TargetMethod)){
                    var owners=inspection.Owners(invoked);
                    if(detached.Overlaps(owners)||pending.Values.Any(other=>other.Overlaps(owners))){
                        context.ReportDiagnostic(Diagnostic.Create(ParallelAccess,invoked.Syntax.GetLocation()));
                    }
                }
            }
        }
    }

    private static AwaitExpressionSyntax? AwaitAt(StatementSyntax statement)=>statement switch{
        ExpressionStatementSyntax{Expression:AwaitExpressionSyntax expression}=>expression,
        LocalDeclarationStatementSyntax local when local.Declaration.Variables.Count==1=>local.Declaration.Variables[0].Initializer?.Value as AwaitExpressionSyntax,
        _=>null,
    };

    private static bool IsParallelJoin(IMethodSymbol method)=>method.ContainingType.ToDisplayString() switch{
        "System.Threading.Tasks.Task"=>method.Name is "WhenAll" or "WhenAny" or "WaitAll" or "WaitAny",
        "System.Threading.Tasks.Parallel"=>method.Name=="Invoke",
        _=>false,
    };

    private static bool IsScheduler(IMethodSymbol method)=>method.ContainingType.ToDisplayString() switch{
        "System.Threading.Tasks.Task"=>method.Name=="Run",
        "System.Threading.Tasks.TaskFactory" or "System.Threading.Tasks.TaskFactory<TResult>"=>method.Name=="StartNew",
        _=>false,
    };

    private static bool IsTask(ITypeSymbol? type)=>type is INamedTypeSymbol named
        &&named.ContainingNamespace.ToDisplayString()=="System.Threading.Tasks"&&named.Name is "Task" or "ValueTask";

    private static bool IsIndependentScopeStart(IInvocationOperation call)=>call.Instance is{} receiver
        &&IsContainer(receiver.Type as INamedTypeSymbol)
        &&call.TargetMethod.Name is "BeginTransaction" or "BeginTransactionAsync" or "BeginRead" or "BeginReadAsync" or "BeginReadOnlyTransactionAsync";

    private static bool MayDeferRows(ITypeSymbol? type)=>type is INamedTypeSymbol named&&(
        named.TypeKind==TypeKind.Interface&&named.ContainingNamespace.ToDisplayString() is "System.Collections.Generic" or "Seamless.Collections"
            &&named.Name is "IEnumerable" or "IAsyncEnumerable" or "ISet" or "IQueryable"
        ||named.Name=="ResultSet"&&named.ContainingNamespace.ToDisplayString()=="Seamless.Database"&&named.ContainingAssembly.Name=="Database");

    private static bool IsContainer(INamedTypeSymbol? type){
        for(var current=type;current is not null;current=current.BaseType){
            if(current.ToDisplayString()=="Seamless.Database.DatabaseContainer"){return true;}
        }
        return false;
    }

    private static bool IsDbHandle(ITypeSymbol? type){
        if(type is not INamedTypeSymbol named){return false;}
        for(var current=named;current is not null;current=current.BaseType){
            var ns=current.ContainingNamespace.ToDisplayString();
            if(ns=="Seamless.Database"&&current.Name is "DatabaseContainer" or "DatabaseSchema" or "DatabaseTransaction" or "Table" or "Relation" or "Set" or "StoredTable"){return true;}
            if(ns=="Seamless.Transactions.Collections"&&current.Name is "TransactionCollection" or "ReadOnlyTransactionCollection" or "TransactionRows"){return true;}
            if(ns=="Seamless.Transactions"&&current.Name=="TransactionScope"||ns=="Seamless.Database.Client"&&current.Name=="NativeTransaction"){return true;}
        }
        return IsContainer(named.ContainingType)
            ||named.ContainingType is{} parent&&IsContainer(parent.ContainingType)&&parent.Name is "Reader" or "TypedTransaction"
            ||named is{Name:"IReader",TypeKind:TypeKind.Interface}&&named.GetMembers("Database").OfType<IPropertySymbol>()
                .Any(property=>property.Type is INamedTypeSymbol{Name:"IReader"} reader&&IsContainer(reader.ContainingType))
            ||named.InstanceConstructors.Any(constructor=>constructor.Parameters.Length==2
                &&constructor.Parameters[0].Type.ToDisplayString()=="Seamless.Database.Client.NativeTransaction"
                &&constructor.Parameters[1].Name=="schemaFingerprint");
    }

    private static IOperation Unwrap(IOperation value){
        while(true){
            switch(value){
                case IConversionOperation conversion:value=conversion.Operand;break;
                case IParenthesizedOperation parenthesized:value=parenthesized.Operand;break;
                default:return value;
            }
        }
    }

    private sealed class Inspection(SemanticModel model,CancellationToken cancellation){
        internal IEnumerable<IOperation> Branches(IOperation operation){
            var value=Unwrap(operation);
            var visited=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            while(value is ILocalReferenceOperation{Type:IArrayTypeSymbol} local&&visited.Add(local.Local)&&this.Initializer(local) is{} initializer){
                value=Unwrap(initializer);
            }
            return value switch{
                IArrayCreationOperation{Initializer:{ } array}=>array.ElementValues,
                ICollectionExpressionOperation collection=>collection.Elements,
                _=>[operation],
            };
        }

        private IEnumerable<IOperation> Expand(IOperation operation,HashSet<ISymbol> visited,bool includeScopeStarts,bool followTaskAlias){
            cancellation.ThrowIfCancellationRequested();
            var value=Unwrap(operation);
            yield return value;
            // 既に取得したスカラー値のキャプチャは、取得元のDB操作を再実行しない。
            if(value is ILocalReferenceOperation local&&!IsDbHandle(local.Type)&&visited.Add(local.Local)&&this.Initializer(local) is{} initializer){
                if((followTaskAlias&&IsTask(local.Type))||local.Type?.TypeKind==TypeKind.Delegate||IsDbHandle(Unwrap(initializer).Type)){
                    foreach(var child in this.Expand(initializer,visited,includeScopeStarts,followTaskAlias)){yield return child;}
                }
            }
            if(!includeScopeStarts&&value is IInvocationOperation call&&IsIndependentScopeStart(call)){
                foreach(var argument in call.Arguments){
                    foreach(var nested in this.Expand(argument,visited,includeScopeStarts,followTaskAlias:false)){yield return nested;}
                }
                yield break;
            }
            foreach(var child in value.ChildOperations){
                foreach(var nested in this.Expand(child,visited,includeScopeStarts,followTaskAlias:false)){yield return nested;}
            }
        }

        internal bool ExportsHandle(IOperation operation)=>this.ExportsHandle(operation,new(SymbolEqualityComparer.Default));

        private bool ExportsHandle(IOperation operation,HashSet<ISymbol> visited){
            var value=Unwrap(operation);
            if(value.ConstantValue is{HasValue:true,Value:null}){return false;}
            if(IsDbHandle(value.Type)){return true;}
            return value switch{
                ILocalReferenceOperation local=>visited.Add(local.Local)&&this.Initializer(local) is{} initializer&&this.ExportsHandle(initializer,visited),
                IDelegateCreationOperation created=>this.ExportsHandle(created.Target,visited),
                IAnonymousFunctionOperation function=>this.Owners(function.Body,new(SymbolEqualityComparer.Default),includeScopeStarts:true).Count!=0,
                IMethodReferenceOperation method=>IsDbHandle(method.Instance?.Type)||!method.Method.IsStatic&&IsDbHandle(method.Method.ContainingType)
                    ||this.MethodOwners(method.Method,visited,includeScopeStarts:true).Any(),
                ITupleOperation or IArrayCreationOperation or IArrayInitializerOperation or ICollectionExpressionOperation
                    or IAnonymousObjectCreationOperation or ISimpleAssignmentOperation or IObjectCreationOperation
                    or IObjectOrCollectionInitializerOperation or IArgumentOperation or IConditionalOperation or ICoalesceOperation
                    =>value.ChildOperations.Any(child=>this.ExportsHandle(child,visited)),
                IPropertyReferenceOperation property when MayDeferRows(property.Type)&&property.Instance is{} source=>this.ExportsHandle(source,visited),
                IInvocationOperation call when MayDeferRows(call.Type)
                    =>(call.Instance is{} receiver&&this.ExportsHandle(receiver,visited))
                        ||call.Arguments.Any(argument=>this.ExportsHandle(argument.Value,visited)),
                _=>false,
            };
        }

        internal HashSet<ISymbol> Owners(IOperation operation)=>this.Owners(operation,new(SymbolEqualityComparer.Default),includeScopeStarts:false);

        private HashSet<ISymbol> Owners(IOperation operation,HashSet<ISymbol> methods,bool includeScopeStarts){
            var owners=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach(var value in this.Expand(operation,new(SymbolEqualityComparer.Default),includeScopeStarts,followTaskAlias:true)){
                if(IsDbHandle(value.Type)&&this.Owner(value,new(SymbolEqualityComparer.Default)) is{} owner){owners.Add(owner);}
                if(value is IMethodReferenceOperation reference){
                    if(reference.Instance is{} instance&&IsDbHandle(instance.Type)&&this.Owner(instance,new(SymbolEqualityComparer.Default)) is{} receiver){owners.Add(receiver);}
                    owners.UnionWith(this.MethodOwners(reference.Method,methods,includeScopeStarts));
                }
                if(value is IInvocationOperation call&&call.TargetMethod.MethodKind==MethodKind.LocalFunction){
                    owners.UnionWith(this.MethodOwners(call.TargetMethod,methods,includeScopeStarts));
                }
            }
            return owners;
        }

        private IEnumerable<ISymbol> MethodOwners(IMethodSymbol method,HashSet<ISymbol> visited,bool includeScopeStarts){
            if(!visited.Add(method.OriginalDefinition)){yield break;}
            foreach(var reference in method.DeclaringSyntaxReferences){
                var syntax=reference.GetSyntax(cancellation);
                var semantic=model.Compilation.GetSemanticModel(syntax.SyntaxTree);
                var operation=semantic.GetOperation(syntax,cancellation);
                var body=operation is ILocalFunctionOperation local?local.Body:operation;
                if(body is null){continue;}
                foreach(var owner in new Inspection(semantic,cancellation).Owners(body,visited,includeScopeStarts)){
                    // 呼び出すたびに作られるローカル取引は、呼び出し間で所有者を共有しない。
                    if(!includeScopeStarts&&owner is ILocalSymbol&&owner.DeclaringSyntaxReferences.Any(declaration=>
                        declaration.SyntaxTree==syntax.SyntaxTree&&syntax.Span.Contains(declaration.Span))){continue;}
                    yield return owner;
                }
            }
        }

        private ISymbol? Owner(IOperation operation,HashSet<ISymbol> visited){
            switch(Unwrap(operation)){
                case IParameterReferenceOperation parameter:return parameter.Parameter;
                case IFieldReferenceOperation field:return field.Field;
                case IInstanceReferenceOperation instance:return instance.Type;
                case IPropertyReferenceOperation property:
                    return property.Instance is{} source?this.Owner(source,visited):property.Property;
                case ILocalReferenceOperation local:
                    if(visited.Add(local.Local)&&this.Initializer(local) is{} initial){
                        var origin=Unwrap(initial);
                        if(origin is IAwaitOperation awaited){origin=Unwrap(awaited.Operation);}
                        if(origin is IObjectCreationOperation created&&created.Arguments.FirstOrDefault() is{} argument&&IsDbHandle(argument.Value.Type)){
                            return this.Owner(argument.Value,visited);
                        }
                        if(origin is IInvocationOperation{TargetMethod.Name:"BeginTransaction" or "BeginTransactionAsync",Instance:{ } parent}
                            &&!IsContainer(parent.Type as INamedTypeSymbol)&&IsDbHandle(parent.Type)){
                            return this.Owner(parent,visited);
                        }
                        if(origin is ILocalReferenceOperation or IParameterReferenceOperation or IPropertyReferenceOperation or IFieldReferenceOperation){
                            return this.Owner(origin,visited);
                        }
                    }
                    return local.Local;
                default:return null;
            }
        }

        private IOperation? Initializer(ILocalReferenceOperation local){
            if(local.Syntax.FirstAncestorOrSelf<StatementSyntax>() is{} current&&current.Parent is BlockSyntax block){
                var semantic=model.Compilation.GetSemanticModel(block.SyntaxTree);
                for(var index=block.Statements.IndexOf(current)-1;index>=0;index--){
                    cancellation.ThrowIfCancellationRequested();
                    if(block.Statements[index] is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}
                        &&semantic.GetOperation(assignment,cancellation) is ISimpleAssignmentOperation{Target:ILocalReferenceOperation target,Value:var value}
                        &&SymbolEqualityComparer.Default.Equals(local.Local,target.Local)){return value;}
                }
            }
            if(local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation) is not VariableDeclaratorSyntax{Initializer:{ } initializer}){return null;}
            return model.Compilation.GetSemanticModel(initializer.SyntaxTree).GetOperation(initializer.Value,cancellation);
        }
    }
}
