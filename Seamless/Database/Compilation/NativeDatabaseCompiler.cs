using Shared.Database.Generation;
using Microsoft.CodeAnalysis.Text;
using Seamless.Database.Rdbms;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Database.Compilation;

/// <summary>ソースを実行せず、解決済みシンボルからDBと読み取り処理を抽出する。</summary>
public sealed partial class NativeDatabaseCompiler{
    public NativeAnalysisResult Analyze(NativeCompilationSnapshot snapshot,string databaseTypeName,CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentException.ThrowIfNullOrWhiteSpace(databaseTypeName);
        var compilation=BuildCompilation(snapshot,cancellationToken,out var generatorDiagnostics);
        var diagnostics=ImmutableArray.CreateBuilder<NativeDiagnostic>();
        foreach(var error in compilation.GetDiagnostics(cancellationToken).Concat(generatorDiagnostics).Where(d=>d.Severity==DiagnosticSeverity.Error)){
            diagnostics.Add(new(error.Id,error.GetMessage(),NativeDiagnosticSeverity.CompilationError,null,Location(error.Location)));
        }
        if(diagnostics.Count>0){return new(new(databaseTypeName,snapshot.Fingerprint,[],[]),diagnostics.ToImmutable());}
        var root=compilation.GetTypeByMetadataName(databaseTypeName);
        if(root is null||!Derives(root,"Seamless.Database.DatabaseContainer")){
            diagnostics.Add(new("NATIVE_DATABASE_TYPE","The selected type must derive from DatabaseContainer.",NativeDiagnosticSeverity.CompilationError,databaseTypeName,null));
            return new(new(databaseTypeName,snapshot.Fingerprint,[],[]),diagnostics.ToImmutable());
        }
        var sqlSignatures=SqlRoutineSignatures.Read(root,compilation);
        var types=new List<INamedTypeSymbol>{root};
        // 型ごとの、目録での名前の前置き(コンテナは空、スキーマは「スキーマ.」)。生成される IReader の表を同じ名前の表へ結び付けるのに使う。
        var prefixes=new Dictionary<INamedTypeSymbol,string>(SymbolEqualityComparer.Default){[root]=""};
        for(var index=0;index<types.Count;index++){
            foreach(var property in types[index].GetMembers().OfType<IPropertySymbol>().Where(p=>!p.IsStatic)){
                if(property.Type is INamedTypeSymbol schema&&Derives(schema,"Seamless.Database.DatabaseSchema")&&prefixes.TryAdd(schema,prefixes[types[index]]+property.Name+".")){types.Add(schema);}
            }
        }
        var tableProperties=types.SelectMany(type=>type.GetMembers().OfType<IPropertySymbol>()).Where(property=>
            !property.IsStatic&&property.Type is INamedTypeSymbol table&&table.ContainingNamespace.ToDisplayString()=="Seamless.Database"
            &&table.Name=="Table").ToArray();
        var binding=new Binding(compilation,diagnostics,cancellationToken,sqlSignatures,tableProperties,root);
        foreach(var type in types){
            foreach(var property in type.GetMembers().OfType<IPropertySymbol>()){
                if(property.Type is INamedTypeSymbol objectType&&objectType.ContainingNamespace.ToDisplayString()=="Seamless.Database"&&objectType.Name=="StoredProcedure"){
                    diagnostics.Add(new("NATIVE_UNSUPPORTED_OBJECT","SQL conversion is not implemented for "+objectType.Name+".",NativeDiagnosticSeverity.Unsupported,Schema(type)+"."+property.Name,Location(property.Locations.First())));continue;
                }
                if(property.Type is not INamedTypeSymbol tableType||tableType.ContainingNamespace.ToDisplayString()!="Seamless.Database"||tableType.Name!="Table"){continue;}
                try{binding.AddTable(property,tableType,prefixes[type]+property.Name);}catch(Unsupported error){binding.Report(Schema(type)+"."+property.Name,error);}
            }
        }
        var queries=ImmutableArray.CreateBuilder<NativeQueryDefinition>();
        var scalarFunctions=ImmutableArray.CreateBuilder<NativeScalarFunction>();
        var sourcePaths=snapshot.Sources.Select(s=>s.Path).ToHashSet(StringComparer.Ordinal);
        foreach(var type in types){
            foreach(var method in type.GetMembers().OfType<IMethodSymbol>().Where(m=>m.MethodKind==MethodKind.Ordinary&&m.DeclaredAccessibility==Accessibility.Public&&!m.IsStatic)){
                var declaration=method.DeclaringSyntaxReferences.Where(r=>sourcePaths.Contains(r.SyntaxTree.FilePath)).Select(r=>r.GetSyntax(cancellationToken)).OfType<MethodDeclarationSyntax>().FirstOrDefault();
                if(declaration is null||method.Name is "Dispose"||method.ReturnsVoid){continue;}
                try{
                    var query=binding.Query(binding.Body(declaration));
                    var parameters=method.Parameters.Select(p=>new NativeParameter(p.Name,TypeName(p.Type),IsNullable(p.Type,p.NullableAnnotation))).ToImmutableArray();
                    queries.Add(new(method.Name,Schema(type),parameters,query,Location(declaration.GetLocation())!));
                }catch(Unsupported error){binding.Report(Schema(type)+"."+method.Name,error);}
            }
        }
        // ビュー・関数は、生成される入口の共通インターフェース(IReader、スキーマは <スキーマ>.IReader)への拡張メンバーとして書く。
        var readers=new Dictionary<INamedTypeSymbol,INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach(var type in types){
            var prefix=prefixes[type];
            INamedTypeSymbol? readerOwner=root;
            if(prefix.Length>0){
                readerOwner=root.GetTypeMembers("Readers").SingleOrDefault();
                foreach(var part in prefix.TrimEnd('.').Split('.')){readerOwner=readerOwner?.GetTypeMembers(part).SingleOrDefault();}
            }
            if(readerOwner?.GetTypeMembers("IReader").SingleOrDefault() is not{TypeKind:TypeKind.Interface} reader){continue;}
            readers[reader]=type;
            binding.ReaderPrefixes[reader]=prefix;
            // 生成されたコンテナ内の入口が継承する名前空間の入口も同じ表へ結び付ける。
            foreach(var inheritedReader in reader.Interfaces){
                if(inheritedReader.Name=="IReader"){
                    readers[inheritedReader]=type;
                    binding.ReaderPrefixes[inheritedReader]=prefix;
                }
            }
        }
        var extensions=ExtensionBlocks(compilation,sourcePaths,cancellationToken).ToArray();
        var viewSymbols=new Dictionary<ISymbol,(string Schema,string Name)>(SymbolEqualityComparer.Default);
        foreach(var extension in extensions){
            if(extension.ExtensionParameter?.Type is not INamedTypeSymbol receiver||!readers.TryGetValue(receiver,out var owner)){continue;}
            var schema=Schema(owner);
            foreach(var method in extension.GetMembers().OfType<IMethodSymbol>().Where(static method=>!method.IsStatic&&method.DeclaredAccessibility==Accessibility.Public)){
                var name=DatabaseSqlNames.Of(method);
                if((binding.RoutineSignature(schema,name)??ScalarSignature(method,schema,name))?.ReturnSqlType is null){continue;}
                binding.RegisterScalarBody(method,schema,name);
            }
        }
        foreach(var extension in extensions){
            if(extension.ExtensionParameter?.Type is not INamedTypeSymbol receiver||!readers.TryGetValue(receiver,out var owner)){continue;}
            foreach(var property in extension.GetMembers().OfType<IPropertySymbol>()){
                if(property is not{IsStatic:false,DeclaredAccessibility:Accessibility.Public}||DatabaseRowCollections.Read(property.Type) is null){continue;}
                // [名前] ビューの名前はプロパティ名(違うときは SqlName)、スキーマは受け手の読み取り口。
                viewSymbols[property.OriginalDefinition]=(Schema(owner),DatabaseSqlNames.Of(property));
            }
        }
        var viewDependencies=viewSymbols.Select(view=>ReadViewDependencies(view.Key,view.Value)).ToArray();

        NativeViewDeclaration? ReadAuthoredDeclaration(ISymbol view){
            var reference=view.DeclaringSyntaxReferences.FirstOrDefault(item=>item.SyntaxTree.FilePath==PublishedSqlObjects.GatewayAuthorPath);
            if(reference?.GetSyntax(cancellationToken) is not PropertyDeclarationSyntax property){return null;}
            var root=reference.SyntaxTree.GetRoot(cancellationToken);
            var ordinal=root.DescendantNodes().OfType<PropertyDeclarationSyntax>().TakeWhile(node=>node.Span!=property.Span).Count();
            return new(ordinal,PublishedSqlObjects.ViewSignature(property));
        }
        NativeViewDependencies ReadViewDependencies(ISymbol view,(string Schema,string Name) identity){
            var pending=new Stack<ISymbol>();
            pending.Push(view);
            var visited=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var targets=new HashSet<NativeViewReference>();
            var columns=new HashSet<NativeViewColumnReference>();
            while(pending.TryPop(out var member)){
                if(!visited.Add(member)){continue;}
                foreach(var declaration in member.DeclaringSyntaxReferences.Where(reference=>sourcePaths.Contains(reference.SyntaxTree.FilePath))){
                    var model=compilation.GetSemanticModel(declaration.SyntaxTree);
                    foreach(var name in declaration.GetSyntax(cancellationToken).DescendantNodes().OfType<SimpleNameSyntax>()){
                        var resolved=model.GetSymbolInfo(name,cancellationToken).Symbol;
                        if(resolved is IPropertySymbol or IFieldSymbol){ReadColumn(name,resolved,model);}
                        if(resolved is IPropertySymbol property){
                            if(SourceRelation(property) is{} target){targets.Add(target);continue;}
                            pending.Push(property.OriginalDefinition);
                        }else if(resolved is IMethodSymbol method){
                            pending.Push((method.ReducedFrom??method).OriginalDefinition);
                        }
                    }
                }
            }
            return new(identity.Schema,identity.Name,targets.OrderBy(target=>target.Schema,StringComparer.Ordinal).ThenBy(target=>target.Name,StringComparer.Ordinal).ToArray()){
                Declaration=ReadAuthoredDeclaration(view),
                Columns=columns.Count==0?null:columns.OrderBy(target=>target.Schema,StringComparer.Ordinal)
                    .ThenBy(target=>target.Name,StringComparer.Ordinal).ThenBy(target=>target.Column,StringComparer.Ordinal).ToArray()
            };

            void ReadColumn(SimpleNameSyntax name,ISymbol symbol,SemanticModel model){
                if(symbol.IsStatic||symbol.DeclaredAccessibility!=Accessibility.Public
                    ||name.Parent is not MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax row}
                    ||model.GetSymbolInfo(row,cancellationToken).Symbol is not IParameterSymbol{ContainingSymbol:IMethodSymbol{MethodKind:MethodKind.AnonymousFunction}} parameter
                    ||!SymbolEqualityComparer.Default.Equals(parameter.Type,symbol.ContainingType)
                    ||name.FirstAncestorOrSelf<LambdaExpressionSyntax>()?.Parent is not ArgumentSyntax{Parent.Parent:InvocationExpressionSyntax call}){
                    return;
                }
                var candidates=call.DescendantNodes().OfType<SimpleNameSyntax>()
                    .Where(candidate=>!candidate.Ancestors().TakeWhile(parent=>parent!=call).Any(parent=>parent is LambdaExpressionSyntax))
                    .Select(candidate=>model.GetSymbolInfo(candidate,cancellationToken).Symbol as IPropertySymbol)
                    .OfType<IPropertySymbol>()
                    .Where(property=>property.Type is INamedTypeSymbol{TypeArguments.Length:>0} source
                        &&SymbolEqualityComparer.Default.Equals(source.TypeArguments[^1],parameter.Type))
                    .Select(SourceRelation).OfType<NativeViewReference>().Distinct().Take(2).ToArray();
                if(candidates.Length!=1){return;}
                var relation=candidates[0];
                if(binding.TryReadColumnName(symbol,out var column)){columns.Add(new(relation.Schema,relation.Name,column));}
            }

            NativeViewReference? SourceRelation(IPropertySymbol property){
                if(viewSymbols.TryGetValue(property.OriginalDefinition,out var viewTarget)){return new(viewTarget.Schema,viewTarget.Name);}
                return property.ContainingType is{} reader&&binding.ReaderPrefixes.TryGetValue(reader,out var prefix)
                    &&binding.TablePaths.TryGetValue(prefix+property.Name,out var table)?new(table.Schema,table.Name):null;
            }
        }
        foreach(var extension in extensions){
            if(extension.ExtensionParameter?.Type is not INamedTypeSymbol receiver||!readers.TryGetValue(receiver,out var owner)){continue;}
            foreach(var member in extension.GetMembers().Where(m=>!m.IsStatic&&m.DeclaredAccessibility==Accessibility.Public)){
                var syntax=member.DeclaringSyntaxReferences.Where(r=>sourcePaths.Contains(r.SyntaxTree.FilePath)).Select(r=>r.GetSyntax(cancellationToken)).FirstOrDefault();
                // [名前] スキーマは受け手の読み取り口、名前はメンバー名(違うときは SqlName)。
                var schema=Schema(owner);
                var name=DatabaseSqlNames.Of(member);
                var declaredSignature=member is IMethodSymbol?binding.RoutineSignature(schema,name):null;
                var routine=declaredSignature;
                if(routine is null&&member is IMethodSymbol methodSignature){routine=ScalarSignature(methodSignature,schema,name);}
                ExpressionSyntax body;ImmutableArray<NativeParameter> parameters=[];
                binding.DeclareOpenParameters(parameters);
                try{
                    if(member is IMethodSymbol scalar&&syntax is MethodDeclarationSyntax scalarSyntax
                        &&routine?.ReturnSqlType is string returnSqlType){
                        parameters=FunctionParameters(scalar,scalarSyntax,routine,schema,owner);
                        if(SqlServer.SqlServerDiagramObjectFlags.IsDiagramFunction(schema,name)&&parameters.Length==0&&returnSqlType=="int"
                            &&binding.ReadDiagramObjectFlags(scalarSyntax) is{} diagramFlags){
                            scalarFunctions.Add(new(schema,name,parameters,TypeName(scalar.ReturnType),returnSqlType,new NativeConstantExpression(0),
                                Location(scalarSyntax.GetLocation())!){DiagramFlags=diagramFlags});
                            continue;
                        }
                        var definition=binding.ScalarDefinition(scalar)??scalarSyntax;
                        binding.DeclareOpenParameters(parameters);
                        var program=binding.ScalarFlow(definition);
                        NativeExpression scalarResult;
                        ImmutableArray<NativeScalarStatement> statements;
                        bool executeAsOwner;
                        try{
                            scalarResult=binding.ScalarBodyOrProgram(definition,parameters,out statements,out executeAsOwner);
                        }
                        catch(Unsupported error){
                            if(program is null){throw binding.FlowError??error;}
                            // 文の流れだけで書ける関数。ほかの製品の書き手は断る。
                            (program,scalarResult,statements,executeAsOwner)=(program with{IsOnlyForm=true,Reason=error.Message},new NativeConstantExpression(null),[],false);
                        }
                        var isSchemaBound=routine.IsSchemaBound;
                        if(declaredSignature is null&&program is null&&scalar.ReturnType.SpecialType==SpecialType.System_String
                            &&parameters.All(static parameter=>SqlServer.SqlServerRoutineCompiler.CanInferAnsiResultsFrom(parameter.SqlServerType))
                            &&SqlServer.SqlServerRoutineCompiler.BoundedAnsiResultWidth(definition.Body,definition.ExpressionBody?.Expression) is int width){
                            var ansiType=FormattableString.Invariant($"varchar({width})");
                            if(executeAsOwner||!statements.IsEmpty||scalarResult is not NativeSqlConversion conversion||conversion.Type!=ansiType){
                                throw new Unsupported("NATIVE_SQL_FUNCTION","ANSI 文字列の戻り型を公開 C# から確定できません。",definition);
                            }
                            returnSqlType=ansiType;
                            isSchemaBound=true;
                        }
                        scalarFunctions.Add(new(schema,name,parameters,TypeName(scalar.ReturnType),returnSqlType,scalarResult,Location(scalarSyntax.GetLocation())!){
                            Statements=statements,ExecuteAsOwner=executeAsOwner,
                            IsSchemaBound=isSchemaBound,NativeSnapshotLanguage=routine.NativeSnapshotLanguage,Plpgsql=program
                        });
                        continue;
                    }
                    if(member is IMethodSymbol rowFunction&&syntax is MethodDeclarationSyntax rowSyntax&&binding.TableFlow(rowSyntax,rowFunction) is{} rowProgram
                        &&(routine??binding.InferInlineFunction(rowFunction,schema,name)) is{} rowSignature){
                        parameters=FunctionParameters(rowFunction,rowSyntax,rowSignature,schema,owner);
                        queries.Add(new(name,schema,parameters,new NativeQuery(null,[]),Location(rowSyntax.GetLocation())!){Plpgsql=rowProgram with{IsOnlyForm=true}});
                        continue;
                    }
                    if(binding.FlowError is{} unreadable&&member is IMethodSymbol){throw unreadable;}
                    if(member is IMethodSymbol tableFunction&&syntax is MethodDeclarationSyntax tableSyntax
                        &&(routine??binding.InferMultiStatementTableFunction(tableSyntax,tableFunction,schema,name)) is {ReturnTableTypes:{} tableTypes} tableSignature){
                        parameters=FunctionParameters(tableFunction,tableSyntax,tableSignature,schema,owner);
                        var function=binding.TableFunctionBody(tableSyntax,tableFunction,tableTypes);
                        queries.Add(new(name,schema,parameters,new NativeQuery(null,[]),Location(tableSyntax.GetLocation())!){TableFunction=function});
                        continue;
                    }
                    if(member is IMethodSymbol inline&&syntax is MethodDeclarationSyntax inlineSyntax
                        &&(routine??binding.InferInlineFunction(inline,schema,name)) is {IsInlineTableFunction:true} inlineSignature){
                        parameters=FunctionParameters(inline,inlineSyntax,inlineSignature,schema,owner);
                        binding.DeclareOpenParameters(parameters);
                        var functionQuery=binding.InlineTableFunctionQuery(inlineSyntax,inline);
                        queries.Add(new(name,schema,parameters,functionQuery,Location(inlineSyntax.GetLocation())!){
                            IsInlineTableFunction=true,IsSchemaBound=inlineSignature.IsSchemaBound,IsNativeTableFunction=inlineSignature.IsNativeTableFunction,
                        });
                        continue;
                    }
                    if(member is IPropertySymbol{IsIndexer:false} property&&syntax is PropertyDeclarationSyntax propertySyntax){body=binding.Body(propertySyntax);}
                    else if(member is IMethodSymbol{MethodKind:MethodKind.Ordinary,ReturnsVoid:false} method&&syntax is MethodDeclarationSyntax methodSyntax){
                        body=binding.Body(methodSyntax);
                        parameters=method.Parameters.Select(p=>new NativeParameter(p.Name,TypeName(p.Type),IsNullable(p.Type,p.NullableAnnotation))).ToImmutableArray();
                    }else{continue;}
                    var query=binding.Query(body);
                    queries.Add(new(name,schema,parameters,query,Location(syntax.GetLocation())!){IsView=member is IPropertySymbol{Type:var rows}&&DatabaseRowCollections.Read(rows) is not null});
                }catch(Unsupported error){binding.Report(schema+"."+name,error);}
            }
        }
        foreach(var tree in compilation.SyntaxTrees.Where(tree=>sourcePaths.Contains(tree.FilePath))){
            var model=compilation.GetSemanticModel(tree);
            foreach(var declaration in tree.GetRoot(cancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>()){
                if(model.GetDeclaredSymbol(declaration,cancellationToken) is not{} method
                    ||method.ContainingNamespace.ToDisplayString()!=root.ContainingNamespace.ToDisplayString()+".Procedures"){continue;}
                var name=DatabaseSqlNames.Of(method);
                var declaredSchema=method.Parameters.FirstOrDefault() is{} first?DatabaseSqlNames.ReceiverSchema(first.Type):null;
                var imported=binding.RoutineSignature(declaredSchema??"dbo",name);
                if(imported is null&&!method.GetAttributes().Any(a=>a.AttributeClass?.ToDisplayString()=="Seamless.Database.ProcedureAttribute")){
                    if(method is {IsStatic:true,DeclaredAccessibility:Accessibility.Public,ReturnType.SpecialType:SpecialType.System_Int32}
                        &&method.Parameters.Length>=2&&method.Parameters[0].Type is INamedTypeSymbol controlReader
                        &&readers.TryGetValue(controlReader,out var controlOwner)&&method.Parameters[1].Type.ToDisplayString() is
                            "Seamless.Database.ISqlProcedureControl" or "Seamless.Database.ISqlProcedureWriteControl"){
                        binding.Report(Schema(controlOwner)+"."+name,new Unsupported("NATIVE_SQL_PROCEDURE",
                            "この手続きの制御や戻り値を SQL Server に復元できません。",declaration));
                    }
                    continue;
                }
                // [名前] 手続きのスキーマは受け手の読み取り口・書き込み口(下で決める)、名前はメソッド名(違うときは SqlName)。
                var schema="dbo";
                try{
                    if(method is{IsStatic:true,IsGenericMethod:false}&&method.Parameters is [{Type:INamedTypeSymbol statementReader},{RefKind:RefKind.None} window,..]
                        &&window.Type.ToDisplayString()=="Seamless.Database.IProcedureExecution"){
                        schema=declaredSchema??schema;
                        if(readers.GetValueOrDefault(statementReader) is not{} statementOwner){
                            throw new Unsupported("NATIVE_SQL_PROCEDURE","手続きの読み取り口または書き込み口を解決できません。",declaration);
                        }
                        schema=Schema(statementOwner);
                        var program=binding.ProcedureFlow(declaration,method);
                        try{
                            var (inputs,statements,owned)=binding.StatementProcedure(declaration,method);
                            queries.Add(new(name,schema,inputs,new NativeQuery(null,[]),Location(declaration.GetLocation())!){
                                IsProcedure=true,ExecuteAsOwner=owned,ProcedureStatements=statements,Plpgsql=program?.Program
                            });
                        }catch(Unsupported error){
                            if(program is not var (flowInputs,flow)){throw binding.FlowError??error;}
                            queries.Add(new(name,schema,flowInputs,new NativeQuery(null,[]),Location(declaration.GetLocation())!){IsProcedure=true,Plpgsql=flow with{IsOnlyForm=true,Reason=error.Message}});
                        }
                        continue;
                    }
                    if(imported is not null&&declaredSchema=="dbo"&&name=="delivery"&&declaration.Body is{} deliveryBody
                        &&method is{IsStatic:true,IsGenericMethod:false,ReturnType.SpecialType:SpecialType.System_Int32}
                        &&method.Parameters is [var deliveryReceiver,{Name:"sqlOutput",RefKind:RefKind.None} deliveryOutput,..]
                        &&deliveryReceiver.Type.Name=="IdboTransaction"&&SymbolEqualityComparer.Default.Equals(deliveryReceiver.Type.ContainingType,root)
                        &&deliveryOutput.Type.ToDisplayString()=="Seamless.Database.ISqlProcedureWriteControl"
                        &&imported.ParameterTypes is ["int","int","datetime2(0)"]
                        &&imported.ParameterNames is ["@d_w_id","@d_o_carrier_id","@timestamp"]
                        &&method.Parameters.Skip(2).Select(static parameter=>parameter.Name).SequenceEqual(["d_w_id","d_o_carrier_id","timestamp"])){
                        var ns=root.ContainingNamespace.ToDisplayString();
                        var settings=SqlServer.SqlServerTransactionalProcedure.ReadDelivery(deliveryBody,ns+"."+root.Name,ns);
                        if(settings is null||imported.ProcedureOptions!=SqlServerProcedureOptions.None){
                            throw new Unsupported("NATIVE_SQL_PROCEDURE","この配達手続きの C# 本体を SQL Server に変換できません。",deliveryBody);
                        }
                        var parameterNames=imported.ParameterNames;
                        var parameterTypes=imported.ParameterTypes;
                        var input=method.Parameters.Skip(2).Select((parameter,index)=>new NativeParameter(parameter.Name,
                            TypeName(parameter.Type),IsNullable(parameter.Type,parameter.NullableAnnotation)){
                            SqlServerName=parameterNames[index],SqlServerType=parameterTypes[index]
                        }).ToImmutableArray();
                        queries.Add(new(name,"dbo",input,new NativeQuery(null,[]),Location(declaration.GetLocation())!){
                            IsProcedure=true,TransactionalProcedure=SqlServer.SqlServerTransactionalProcedure.Delivery(settings)
                        });
                        continue;
                    }
                    var writeControl=method.ReturnType.SpecialType==SpecialType.System_Int32
                        &&method.Parameters is [_,{RefKind:RefKind.None} control,_]&&control.Type.ToDisplayString()=="Seamless.Database.ISqlProcedureWriteControl";
                    if(!method.IsStatic||method.IsGenericMethod||method.Parameters.Length==0
                        ||method.Parameters[0].Type is not INamedTypeSymbol receiver){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","読み取り用の入口を受け取る手続きだけを書き出せます。",declaration);
                    }
                    var owner=readers.GetValueOrDefault(receiver);
                    if(writeControl&&SymbolEqualityComparer.Default.Equals(receiver.ContainingType,root)&&receiver.Interfaces is [var readInterface]){
                        owner=readers.GetValueOrDefault(readInterface);
                    }
                    if(owner is null){throw new Unsupported("NATIVE_SQL_PROCEDURE","手続きの読み取り口または書き込み口を解決できません。",declaration);}
                    schema=Schema(owner);
                    var options=imported?.ProcedureOptions??SqlServerProcedureOptions.None;
                    if(writeControl){
                        var withoutRowCount=binding.SuppressesProcedureRowCount(declaration,method.Parameters[1]);
                        var sqlOutput=method.Parameters[2];
                        if(sqlOutput.RefKind!=RefKind.Ref||sqlOutput.Type is not INamedTypeSymbol{
                                OriginalDefinition.SpecialType:SpecialType.System_Nullable_T,TypeArguments:[{SpecialType:SpecialType.System_Int32}]}
                            ||binding.OptionalOutputDefault(method) is not int defaultValue
                            ||options!=SqlServerProcedureOptions.None||!withoutRowCount){
                            throw new Unsupported("NATIVE_SQL_PROCEDURE","書き込み手続きの OUTPUT 引数または設定を復元できません。",declaration.ParameterList);
                        }
                        var parameter=new NativeParameter(sqlOutput.Name,"System.Int32",true){
                            SqlServerType="int",SqlServerName="@"+sqlOutput.Name,DefaultValue=new(defaultValue),IsOutput=true
                        };
                        queries.Add(new(name,schema,[parameter],new NativeQuery(null,[]),Location(declaration.GetLocation())!){
                            IsProcedure=true,ProcedureOptions=SqlServerProcedureOptions.NoCount,
                            ProcedureStatements=binding.ProcedureStatements(declaration,method.Parameters[1],sqlOutput)
                        });
                        continue;
                    }
                    if(method.ReturnType.SpecialType==SpecialType.System_Int32&&method.Parameters is [_,var output]
                        &&output.Type.ToDisplayString()=="Seamless.Database.ISqlProcedureControl"&&output.RefKind==RefKind.None){
                        if(imported is not null&&(imported.ParameterTypes.Length!=0||imported.ParameterNames.Length!=0)
                            ||options!=SqlServerProcedureOptions.None){
                            throw new Unsupported("NATIVE_SQL_PROCEDURE","PRINT 手続きの引数またはセッション設定を復元できません。",declaration.ParameterList);
                        }
                        var withoutRowCount=binding.SuppressesProcedureRowCount(declaration,output);
                        queries.Add(new(name,schema,[],new NativeQuery(null,[]),Location(declaration.GetLocation())!){
                            IsProcedure=true,ProcedureOptions=SqlServerProcedureOptions.ReturnZero
                                |(withoutRowCount?SqlServerProcedureOptions.NoCount:SqlServerProcedureOptions.None),
                            ProcedurePrints=binding.ProcedurePrints(declaration,output,withoutRowCount)
                        });
                        continue;
                    }
                    var salesOrder=imported is not null&&SqlServer.SqlServerTransactionalProcedure.IsSalesOrderInsert(schema,name);
                    if(method.Parameters.Skip(1).Any(p=>(p.RefKind!=RefKind.None
                            &&!(salesOrder&&p.Ordinal==1&&p.RefKind==RefKind.Ref&&p.Type is INamedTypeSymbol{
                                OriginalDefinition.SpecialType:SpecialType.System_Nullable_T,TypeArguments:[{SpecialType:SpecialType.System_Int32}]}))
                        ||p.IsParams||(p.IsOptional&&(imported is null||!p.HasExplicitDefaultValue)))){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","参照引数や既定引数はこの手続きの逆変換に対応していません。",declaration.ParameterList);
                    }
                    var (body,assignment,executeAsOwner)=binding.ProcedureBody(declaration,method);
                    body=binding.UnwrapRowCountNotification(body,out var suppressRowCount);
                    if(suppressRowCount){options|=SqlServerProcedureOptions.NoCount;}
                    const SqlServerProcedureOptions ownerOptions=SqlServerProcedureOptions.NoCount|SqlServerProcedureOptions.XactAbort|SqlServerProcedureOptions.ReturnZero;
                    if(method.ReturnType is not INamedTypeSymbol{Name:"ResultSet"} result
                        ||result.ContainingNamespace.ToDisplayString()!="Seamless.Database"){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","単一の結果セットを返す手続きだけを書き出せます。",body);
                    }
                    var sqlTypes=imported?.ParameterTypes;
                    var sqlNames=imported?.ParameterNames;
                    if(imported is not null&&(sqlTypes!.Length!=method.Parameters.Length-1||sqlNames!.Length!=sqlTypes.Length)){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","C# の引数と SQL Server の引数定義が一致しません。",declaration.ParameterList);
                    }
                    var parameters=method.Parameters.Skip(1).Select((p,index)=>{
                        var parameterDefault=imported?.ParameterDefaults.SingleOrDefault(item=>item.Ordinal==index);
                        if(parameterDefault is not null&&(imported is null||p.HasExplicitDefaultValue
                            ||!(salesOrder||SqlServer.SqlServerTransactionalProcedure.IsShipInfoWrapper(schema,name)
                                ||SqlServer.SqlServerTransactionalProcedure.IsDiagramProcedure(schema,name))
                            ||parameterDefault.Value is not (null or int or bool))){
                            throw new Unsupported("NATIVE_SQL_PROCEDURE","SQL Server の引数の既定値を復元できません。",
                                declaration.ParameterList.Parameters[index+1]);
                        }
                        return new NativeParameter(p.Name,TypeName(p.Type),IsNullable(p.Type,p.NullableAnnotation)){
                            SqlServerType=sqlTypes?[index],
                            SqlServerName=sqlNames?[index],
                            IsOutput=salesOrder&&p.RefKind==RefKind.Ref,
                            DefaultValue=parameterDefault is not null?new(parameterDefault.Value)
                                :p.HasExplicitDefaultValue?new(p.ExplicitDefaultValue):null
                        };
                    }).ToImmutableArray();
                    var (resultBody,emptyResultCheck)=binding.UnwrapEmptyResultCheck(body,executeAsOwner);
                    var temporal=binding.ReadTemporalChanges(resultBody,method,parameters,executeAsOwner,assignment);
                    var sequence=binding.ReadSequenceMaintenance(body,method,parameters,executeAsOwner,assignment);
                    var population=binding.ReadDateDimensionPopulation(body,method,parameters,executeAsOwner,assignment);
                    var migration=binding.ReadUnparameterizedProgram<SqlServer.SqlServerStagedDimensionMigration>(body,parameters,executeAsOwner,assignment,"RestoreStagedDimensionMigration");
                    var factMigration=binding.ReadUnparameterizedProgram<SqlServer.SqlServerStagedFactMigration>(body,parameters,executeAsOwner,assignment,"RestoreStagedFactMigration");
                    var lineage=binding.ReadLineageAllocation(body,method,parameters,executeAsOwner,assignment);
                    var reseed=binding.ReadUnparameterizedProgram<SqlServer.SqlServerEtlReseed>(body,parameters,executeAsOwner,assignment,"RestoreEtlReseed");
                    var polybase=binding.ReadUnparameterizedProgram<SqlServer.SqlServerPolybaseConfiguration>(body,parameters,!executeAsOwner,assignment,"RestorePolybaseConfiguration");
                    var partition=binding.ReadUnparameterizedProgram<SqlServer.SqlServerPartitionedColumnstoreConfiguration>(body,parameters,executeAsOwner,assignment,"RestorePartitionedColumnstoreConfiguration");
                    var transactionPartition=binding.ReadUnparameterizedProgram<SqlServer.SqlServerTransactionPartitionMaintenance>(body,parameters,executeAsOwner,assignment,"RestoreTransactionPartitionMaintenance");
                    var procedureSequence=binding.ReadProcedureSequence(body,parameters,executeAsOwner,assignment);
                    var inMemory=binding.ReadUnparameterizedProgram<SqlServer.SqlServerInMemoryConfiguration>(body,parameters,!executeAsOwner,assignment,"RestoreInMemoryConfiguration");
                    var warehouseInMemory=binding.ReadUnparameterizedProgram<SqlServer.SqlServerWarehouseInMemoryConfiguration>(
                        body,parameters,!executeAsOwner,assignment,"RestoreWarehouseInMemoryConfiguration");
                    var largeSale=binding.ReadLargeSalePopulation(body,method,parameters,executeAsOwner,assignment);
                    var stockLevel=binding.ReadStockLevel(body,method,parameters,executeAsOwner,assignment);
                    var transactional=binding.ReadTransactionalProcedure(body,method,parameters,executeAsOwner,assignment);
                    if(salesOrder&&transactional is null){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","受注登録手続きの型付き定義がありません。",body);
                    }
                    var roleMaintenance=binding.ReadRoleMaintenance(body,method,parameters,executeAsOwner,assignment);
                    var policyRemoval=binding.ReadPolicyRemoval(body,parameters,executeAsOwner,assignment);
                    var policyApplication=binding.ReadUnparameterizedProgram<SqlServer.SqlServerPolicyApplication>(body,parameters,executeAsOwner,assignment,"RestorePolicyApplication");
                    var auditMaintenance=binding.ReadUnparameterizedProgram<SqlServer.SqlServerAuditMaintenance>(body,parameters,!executeAsOwner,assignment,"RestoreAuditMaintenance");
                    var fullTextConfiguration=binding.ReadUnparameterizedProgram<SqlServer.SqlServerFullTextConfiguration>(body,parameters,executeAsOwner,assignment,"RestoreFullTextConfiguration");
                    var temporalReactivation=binding.ReadUnparameterizedProgram<SqlServer.SqlServerTemporalReactivation>(body,parameters,!executeAsOwner,assignment,"RestoreTemporalReactivation");
                    var temporalDeactivation=binding.ReadUnparameterizedProgram<SqlServer.SqlServerTemporalDeactivation>(body,parameters,!executeAsOwner,assignment,"RestoreTemporalDeactivation");
                    var simulationCleanup=binding.ReadSimulationCleanup(body,parameters,executeAsOwner,assignment);
                    var simulationInstallation=binding.ReadUnparameterizedProgram<SqlServer.SqlServerSimulationInstallation>(body,parameters,executeAsOwner,assignment,"RestoreSimulationInstallation");
                    var columnstore=binding.ReadUnparameterizedProgram<SqlServer.SqlServerColumnstoreMaintenance>(body,parameters,executeAsOwner,assignment,"RestoreColumnstoreMaintenance");
                    var hasSpecializedBody=temporal is not null||sequence is not null||population is not null||migration is not null||factMigration is not null
                        ||lineage is not null||reseed is not null||polybase is not null||partition is not null||transactionPartition is not null
                        ||procedureSequence is not null||inMemory is not null||warehouseInMemory is not null||largeSale is not null||stockLevel is not null
                        ||transactional is not null||roleMaintenance is not null||policyRemoval is not null||policyApplication is not null
                        ||auditMaintenance is not null||fullTextConfiguration is not null||temporalReactivation is not null||temporalDeactivation is not null
                        ||simulationCleanup is not null||simulationInstallation is not null||columnstore is not null;
                    var (query,rowCount)=hasSpecializedBody
                        ?(new NativeQuery(null,[]),(int?)null):binding.ProcedureQuery(resultBody);
                    var expectedOptions=polybase is not null||partition is not null||transactionPartition is not null
                        ||inMemory is not null||warehouseInMemory is not null||columnstore is not null||policyApplication is not null
                        ||auditMaintenance is not null||simulationInstallation is not null
                        ?SqlServerProcedureOptions.NoCount|SqlServerProcedureOptions.XactAbort
                         :temporalReactivation is not null||temporalDeactivation is not null?SqlServerProcedureOptions.NoCount
                         :fullTextConfiguration is not null?SqlServerProcedureOptions.None
                         :transactional is not null?transactional.ProcedureOptions(schema,name)
                        :executeAsOwner?(reseed is null?ownerOptions:SqlServerProcedureOptions.NoCount):SqlServerProcedureOptions.None;
                    var ordinaryNoCount=!executeAsOwner&&!hasSpecializedBody&&options==SqlServerProcedureOptions.NoCount;
                    if((query.RecursiveCte is null?options!=expectedOptions&&!ordinaryNoCount:options is not (SqlServerProcedureOptions.None or SqlServerProcedureOptions.NoCount))||executeAsOwner&&imported is null){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","所有者実行と結果セット手続きの SQL Server 設定が一致しません。",declaration);
                    }
                    queries.Add(new(name,schema,parameters,query,Location(declaration.GetLocation())!){
                        IsProcedure=true,SqlRowCount=rowCount,Assignment=assignment,ExecuteAsOwner=executeAsOwner,ProcedureOptions=options,
                        TemporalChanges=temporal,SequenceMaintenance=sequence,EmptyResultCheck=emptyResultCheck,DateDimensionPopulation=population,
                        StagedDimensionMigration=migration,StagedFactMigration=factMigration,LineageAllocation=lineage,EtlReseed=reseed,PolybaseConfiguration=polybase,
                        PartitionedColumnstoreConfiguration=partition,TransactionPartitionMaintenance=transactionPartition,
                        ProcedureSequence=procedureSequence,InMemoryConfiguration=inMemory,WarehouseInMemoryConfiguration=warehouseInMemory,
                        LargeSalePopulation=largeSale,StockLevel=stockLevel,
                        TransactionalProcedure=transactional,RoleMaintenance=roleMaintenance,PolicyRemoval=policyRemoval,PolicyApplication=policyApplication,
                        TemporalReactivation=temporalReactivation,TemporalDeactivation=temporalDeactivation,
                        SimulationCleanup=simulationCleanup,SimulationInstallation=simulationInstallation,ColumnstoreMaintenance=columnstore,
                        AuditMaintenance=auditMaintenance,FullTextConfiguration=fullTextConfiguration
                    });
                }catch(Unsupported error){binding.Report(schema+"."+name,error);}
            }
        }
        return new(new NativeDatabaseDefinition(root.Name,snapshot.Fingerprint,binding.Tables.ToImmutableArray(),queries.ToImmutable()){
            ScalarFunctions=scalarFunctions.ToImmutable()
        },diagnostics.ToImmutable()){
            TableRules=PublishedTableRule.Read(compilation,root,binding.TablePaths,cancellationToken),
            ViewDependencies=viewDependencies
        };

    }

    private static SqlRoutineSignature? ScalarSignature(IMethodSymbol method,string schema,string name){
        if(method.IsGenericMethod||method.ReturnsByRef||method.ReturnsByRefReadonly
            ||SqlRoutineSignatures.ScalarSqlType(TypeName(method.ReturnType)) is not{} returnType
            ||method.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None||parameter.IsParams||parameter.IsOptional)){return null;}
        var parameters=method.Parameters.Select(parameter=>SqlRoutineSignatures.ScalarSqlType(TypeName(parameter.Type))).ToArray();
        if(parameters.Any(static type=>type is null)){return null;}
        return new(schema,name,parameters.Select(static type=>SqlRoutineType.Parse(type!)).ToArray(),method.Parameters.Select(static parameter=>"@"+parameter.Name).ToArray()){
            ReturnValue=SqlRoutineType.Parse(returnType)
        };
    }

    private static ImmutableArray<NativeParameter> FunctionParameters(IMethodSymbol method,MethodDeclarationSyntax syntax,SqlRoutineSignature origin,string schema,INamedTypeSymbol owner){
        var types=origin.ParameterTypes;
        var names=origin.ParameterNames;
        if(schema!=Schema(owner)||method.IsGenericMethod||types.Length!=method.Parameters.Length||names.Length!=types.Length
            ||types.Any(static item=>item is null)||names.Any(static item=>item is null)
            ||method.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None||parameter.IsParams||parameter.IsOptional)){
            throw new Unsupported("NATIVE_SQL_FUNCTION","関数の C# 引数と SQL Server の署名が一致しません。",syntax);
        }
        return method.Parameters.Select((parameter,index)=>new NativeParameter(parameter.Name,TypeName(parameter.Type),
            IsNullable(parameter.Type,parameter.NullableAnnotation)){SqlServerType=types[index],SqlServerName=names[index]}).ToImmutableArray();
    }

    /// <summary>ネイティブ実行用アセンブリを生成する。読み込み・実行・比較は呼出し側の責務。</summary>
    public NativeAssemblyArtifact Emit(NativeCompilationSnapshot snapshot,CancellationToken cancellationToken=default){
        var compilation=BuildCompilation(snapshot,cancellationToken,out var generatorDiagnostics);
        var resource=new PublishedSqlObjects(snapshot.Sources.ToArray(),snapshot.Defines.ToArray(),snapshot.CheckOverflow).AsResource();
        using var stream=new MemoryStream();var result=compilation.Emit(stream,manifestResources:[resource],cancellationToken:cancellationToken);
        var diagnostics=result.Diagnostics.Concat(generatorDiagnostics).Where(d=>d.Severity==DiagnosticSeverity.Error).Select(d=>new NativeDiagnostic(d.Id,d.GetMessage(),NativeDiagnosticSeverity.CompilationError,null,Location(d.Location))).ToImmutableArray();
        ImmutableArray<byte>bytes=[];
        if(result.Success&&diagnostics.Length==0){bytes=ImmutableArray.CreateRange(stream.ToArray());}
        return new(snapshot.Fingerprint,bytes,diagnostics);
    }

    internal static CSharpCompilation BuildCompilation(NativeCompilationSnapshot snapshot,CancellationToken cancellationToken,out ImmutableArray<Diagnostic>generatorDiagnostics){
        ArgumentNullException.ThrowIfNull(snapshot);
        // 利用者の問い合わせに FLinq が作る差し替えのコードも、元の組み立てと同じく許す。
        var parse=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:snapshot.Defines).WithFeatures([new("InterceptorsNamespaces","Intercept"),new("InterceptorsPreviewNamespaces","Intercept")]);
        var trees=snapshot.Sources.Select(s=>CSharpSyntaxTree.ParseText(s.Content,parse,s.Path,cancellationToken:cancellationToken)).ToArray();
        var compilation=CSharpCompilation.Create("SeamlessAnalysis_"+snapshot.Fingerprint,trees,snapshot.ReferenceImages.Select(i=>MetadataReference.CreateFromImage(i)),new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,checkOverflow:snapshot.CheckOverflow,nullableContextOptions:NullableContextOptions.Enable,optimizationLevel:OptimizationLevel.Release,deterministic:true));
        GeneratorDriver driver=CSharpGeneratorDriver.Create([
            new global::Shared.Database.Generation.DatabaseSchemaGeneration().AsSourceGenerator(),
            new global::Shared.Database.Generation.DatabaseContainerGeneration().AsSourceGenerator(),
            new global::Seamless.FLinq.Generator.FLinqIncrementalGenerator().AsSourceGenerator()
        ],parseOptions:parse);
        driver.RunGeneratorsAndUpdateCompilation(compilation,out var updated,out generatorDiagnostics,cancellationToken);
        return (CSharpCompilation)updated;
    }

    // DB生成器の入口のインターフェース名(Shared/Database.Generation の ReaderInterface と同じ規則)。
    private static IEnumerable<INamedTypeSymbol> ExtensionBlocks(CSharpCompilation compilation,HashSet<string> sourcePaths,CancellationToken cancellationToken){
        var seen=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach(var tree in compilation.SyntaxTrees.Where(tree=>sourcePaths.Contains(tree.FilePath))){
            var model=compilation.GetSemanticModel(tree);
            foreach(var declaration in tree.GetRoot(cancellationToken).DescendantNodes().OfType<ClassDeclarationSyntax>()){
                if(model.GetDeclaredSymbol(declaration,cancellationToken) is not{IsStatic:true} type){continue;}
                foreach(var extension in type.GetTypeMembers().Where(static item=>item.IsExtension)){if(seen.Add(extension)){yield return extension;}}
            }
        }
    }
    private static bool Derives(INamedTypeSymbol type,string name){for(var current=type;current is not null;current=current.BaseType){if(current.ToDisplayString()==name){return true;}}return false;}
    private static string TypeName(ITypeSymbol type){if(type is INamedTypeSymbol n&&n.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){type=n.TypeArguments[0];}return type.ToDisplayString(new SymbolDisplayFormat(typeQualificationStyle:SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces));}
    // 重ならない行の集まり(ISet)を返すか。それ以外の列挙(IEnumerable)には、重なる行がありうる。
    private static bool ReturnsSet(IMethodSymbol method)=>DatabaseRowCollections.Read(method.ReturnType) is{AllowsDuplicates:false};
    private static bool IsNullable(ITypeSymbol type,NullableAnnotation annotation)=>annotation==NullableAnnotation.Annotated||(type is INamedTypeSymbol n&&n.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T);
    // [名前] スキーマ型ならその名前(違うときは SqlName)、Container の直下は dbo。
    private static string Schema(INamedTypeSymbol type){
        for(var current=type.BaseType;current is not null;current=current.BaseType){
            if(current.ToDisplayString()=="Seamless.Database.DatabaseSchema"){return DatabaseSqlNames.Of(type);}
        }
        return "dbo";
    }
    internal static NativeSourceLocation?Location(Location location){if(!location.IsInSource){return null;}var line=location.GetLineSpan();return new(line.Path,location.SourceSpan.Start,location.SourceSpan.Length,line.StartLinePosition.Line+1,line.StartLinePosition.Character+1);}

    private sealed class Unsupported(string code,string message,SyntaxNode node):Exception(message){public string Code{get;}=code;public SyntaxNode Node{get;}=node;}

    private sealed partial class Binding(CSharpCompilation compilation,ImmutableArray<NativeDiagnostic>.Builder diagnostics,CancellationToken cancellationToken,
        IReadOnlyDictionary<(string Schema,string Name),SqlRoutineSignature> sqlSignatures,IPropertySymbol[] tableProperties,INamedTypeSymbol databaseType){
        internal SqlRoutineSignature? RoutineSignature(string schema,string name)=>sqlSignatures.GetValueOrDefault((schema,name));
        private readonly Dictionary<SyntaxTree,SemanticModel> semanticModels=new();
        private readonly Dictionary<IPropertySymbol,NativeTable>tables=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<string,NativeTable>tablesByPath=new(StringComparer.Ordinal);
        // 生成される入口のインターフェース(ルートとスキーマの IReader)と、目録での名前の前置き。ビュー・関数の本体の q.X を表へ結び付ける。
        public Dictionary<INamedTypeSymbol,string> ReaderPrefixes{get;}=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol,string>columns=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol,ISymbol> groupRows=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol,NativeExpression> scalarLocals=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol,MethodDeclarationSyntax> scalarDefinitions=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol,(string Schema,string Name)> scalarHelperTargets=new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol,NativeGroup> rollupGroups=new(SymbolEqualityComparer.Default);
        private IParameterSymbol? nullableJoinRow;
        private IParameterSymbol? procedurePrintOutput;
        private IParameterSymbol? procedureOutputArgument;
        private (IParameterSymbol Parameter,ImmutableArray<string> Columns)? recursiveSource;
        private readonly HashSet<ISymbol> singletonRows=new(SymbolEqualityComparer.Default);
        private readonly List<ISymbol?> subqueryRows=[];
        private ISymbol? activeRow;
        private readonly HashSet<IMethodSymbol> queryExpansions=new(SymbolEqualityComparer.Default);
        public IEnumerable<NativeTable>Tables=>this.tables.Values;

        private ITypeSymbol? tableFunctionRow;
        // 戻り表を持つ関数の、列の SQL の型。
        private string[]? tableFunctionTypes;

        internal SqlRoutineSignature? InferInlineFunction(IMethodSymbol method,string schema,string name){
            if(DatabaseRowCollections.Read(method.ReturnType) is null){return null;}
            var types=method.Parameters.Select(parameter=>SqlRoutineSignatures.ScalarSqlType(TypeName(parameter.Type))).ToArray();
            if(types.Any(static type=>type is null)){return null;}
            return new(schema,name,types.Select(static type=>SqlRoutineType.Parse(type!)).ToArray(),
                method.Parameters.Select(static parameter=>"@"+parameter.Name).ToArray()){IsInlineTableFunction=true};
        }

        internal SqlRoutineSignature? InferMultiStatementTableFunction(MethodDeclarationSyntax declaration,IMethodSymbol method,string schema,string name){
            if(this.TableFunctionRow(method.ReturnType,out var projected) is not INamedTypeSymbol row||
                row.ContainingNamespace.ToDisplayString()!=databaseType.ContainingNamespace.ToDisplayString()+".Functions"||
                this.TableFunctionIterator(declaration,row,projected)?.Statements.LastOrDefault() is not YieldStatementSyntax exit||
                !exit.IsKind(SyntaxKind.YieldBreakStatement)||
                row.InstanceConstructors.Where(ctor=>ctor.DeclaredAccessibility==Accessibility.Public&&ctor.Parameters.Length>0).ToArray() is not [var constructor]){
                return null;
            }
            var parameters=method.Parameters.Select(parameter=>SqlRoutineSignatures.ScalarSqlType(TypeName(parameter.Type))).ToArray();
            var columns=constructor.Parameters.Select(parameter=>{
                if(FunctionColumnLength(row,parameter) is{} width){return FormattableString.Invariant($"nvarchar({width})");}
                return SqlRoutineSignatures.ScalarSqlType(TypeName(parameter.Type));
            }).ToArray();
            if(parameters.Any(static type=>type is null)||columns.Any(static type=>type is null)){return null;}
            return new(schema,name,parameters.Select(static type=>SqlRoutineType.Parse(type!)).ToArray(),
                method.Parameters.Select(static parameter=>"@"+parameter.Name).ToArray()){
                ReturnColumns=columns.Select(static type=>SqlRoutineType.Parse(type!)).ToArray()
            };
        }

        private ITypeSymbol? TableFunctionRow(ITypeSymbol type,out bool projected){
            projected=false;
            if(type is not INamedTypeSymbol{TypeArguments:[var row]} sequence){return null;}
            if(sequence.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T){return row;}
            projected=SymbolEqualityComparer.Default.Equals(sequence.OriginalDefinition,
                compilation.GetTypeByMetadataName("Seamless.Collections.ISet`1"));
            if(projected){return row;}
            return null;
        }

        private ExpressionSyntax? ProjectedTableFunctionRows(ExpressionSyntax? expression){
            // 取り込み生成器が SQL の多重度を保つために付ける恒等射影だけを外す。
            if(expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var source,
                    {Expression:SimpleLambdaExpressionSyntax{Parameter:var parameter,ExpressionBody:IdentifierNameSyntax result}}]} call
                &&this.Symbol(call) is IMethodSymbol{IsStatic:true,ReducedFrom:null,Name:"ProjectRows",TypeArguments:[var sourceType,var resultType]} projection
                &&SymbolEqualityComparer.Default.Equals(projection.ContainingType,
                    compilation.GetTypeByMetadataName("Seamless.Database.SqlServer.Functions.SqlProjection"))
                &&SymbolEqualityComparer.Default.Equals(sourceType,resultType)
                &&this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken) is{} argument
                &&SymbolEqualityComparer.Default.Equals(argument,this.Symbol(result))){
                return source.Expression;
            }
            return null;
        }

        internal NativeQuery InlineTableFunctionQuery(MethodDeclarationSyntax declaration,IMethodSymbol method){
            if(this.TableFunctionRow(method.ReturnType,out _) is not{} row){
                throw new Unsupported("NATIVE_SQL_FUNCTION","インラインテーブル値関数は IEnumerable<T> または公開用の ISet<T> を返す必要があります。",declaration.ReturnType);
            }
            if(this.EmptyExit(declaration) is var (exit,rest)){
                var rows=Rows(rest);
                return rows with{Stages=rows.Stages.Add(new NativeFilter(this.ReadTest(exit,false).Sql))};
            }
            return Rows(this.Body(declaration));

            NativeQuery Rows(ExpressionSyntax body){
                if(body is InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:BaseObjectCreationExpressionSyntax constructor}]} single
                    &&this.Symbol(single) is IMethodSymbol{Name:"Of",ContainingType:{} owner,TypeArguments:[var element]}
                    &&owner.ToDisplayString()=="Seamless.Linq.Set"&&SymbolEqualityComparer.Default.Equals(element,row)){
                    this.tableFunctionRow=row;
                    try{return new NativeQuery(null,[new NativeSelect(this.ProjectionColumns(constructor))]){Singleton=0};}
                    finally{this.tableFunctionRow=null;}
                }
                body=this.ProjectedTableFunctionRows(body)??body;
                this.tableFunctionRow=row;
                try{return this.Query(body);}
                finally{this.tableFunctionRow=null;}
            }
        }

        private BlockSyntax? TableFunctionIterator(MethodDeclarationSyntax declaration,INamedTypeSymbol row,bool projected){
            if(declaration.Body is not{} functionBody){return null;}
            if(projected){
                if(functionBody.Statements is not [ReturnStatementSyntax returned,LocalFunctionStatementSyntax{Body:{} localBody} iterator]
                    ||this.ProjectedTableFunctionRows(returned.Expression) is not InvocationExpressionSyntax{ArgumentList.Arguments.Count:0} call
                    ||this.Model(iterator).GetDeclaredSymbol(iterator,cancellationToken) is not IMethodSymbol{Parameters.Length:0} localMethod
                    ||!SymbolEqualityComparer.Default.Equals(localMethod,this.Symbol(call))
                    ||!SymbolEqualityComparer.Default.Equals(row,this.TableFunctionRow(localMethod.ReturnType,out var localProjected))
                    ||localProjected){
                    return null;
                }
                return localBody;
            }
            return functionBody;
        }

        internal NativeTableFunction TableFunctionBody(MethodDeclarationSyntax declaration,IMethodSymbol method,string[] sqlTypes){
            static Unsupported Unexpected(SyntaxNode node)=>new("NATIVE_SQL_FUNCTION","戻り表を作る C# の宣言または本体を復元できません。",node);
            if(this.TableFunctionRow(method.ReturnType,out var projected) is not INamedTypeSymbol row||sqlTypes.Length==0||
                row.InstanceConstructors.Where(ctor=>ctor.Parameters.Length==sqlTypes.Length).ToArray() is not [var constructor]||
                this.TableFunctionIterator(declaration,row,projected) is not{} functionBody){
                throw Unexpected(declaration);
            }
            if(functionBody.Statements.ToArray() is not [..var body,YieldStatementSyntax exit]||!exit.IsKind(SyntaxKind.YieldBreakStatement)){
                throw Unexpected(functionBody);
            }
            var columns=constructor.Parameters.Select((parameter,index)=>{
                var property=row.GetMembers(parameter.Name).OfType<IPropertySymbol>().SingleOrDefault();
                if(property is null||sqlTypes[index] is not string type){throw Unexpected(declaration.ReturnType);}
                var clrType=TypeName(parameter.Type);
                return new NativeTableFunctionColumn(this.ColumnName(property),clrType,type,IsNullable(parameter.Type,parameter.NullableAnnotation));
            }).ToImmutableArray();
            this.tableFunctionRow=row;
            this.tableFunctionTypes=sqlTypes;
            try{return new(columns,body.SelectMany(Read).ToImmutableArray());}
            finally{
                this.tableFunctionRow=null;
                this.tableFunctionTypes=null;
            }

            IEnumerable<NativeScalarStatement> Read(StatementSyntax statement){
                if(statement is BlockSyntax block){return block.Statements.SelectMany(Read);}
                if(statement is IfStatementSyntax branch){
                    var predicate=branch.Condition;
                    if(predicate is BinaryExpressionSyntax{Right:LiteralExpressionSyntax literal} comparison&&
                        comparison.IsKind(SyntaxKind.EqualsExpression)&&literal.IsKind(SyntaxKind.TrueLiteralExpression)){
                        predicate=comparison.Left;
                    }
                    return [new NativeScalarIf(this.Condition(predicate),Read(branch.Statement).ToImmutableArray(),
                        branch.Else is{} other?Read(other.Statement).ToImmutableArray():[])];
                }
                if(statement is ForEachStatementSyntax loop&&
                    (loop.Statement is BlockSyntax{Statements:[var single]}?single:loop.Statement) is YieldStatementSyntax{Expression:{} value} yield&&
                    yield.IsKind(SyntaxKind.YieldReturnStatement)&&SymbolEqualityComparer.Default.Equals(this.Symbol(value),this.Model(loop).GetDeclaredSymbol(loop,cancellationToken))){
                    var query=this.Query(loop.Expression);
                    if(query.Stages.LastOrDefault() is not NativeSelect projection||
                        !projection.Columns.Select(static column=>column.Name).SequenceEqual(columns.Select(static column=>column.Name),StringComparer.Ordinal)){
                        throw Unexpected(loop);
                    }
                    return [new NativeTableFunctionInsert(query)];
                }
                throw Unexpected(statement);
            }
        }
        private SemanticModel Model(SyntaxNode node){
            var tree=node.SyntaxTree;
            if(!this.semanticModels.TryGetValue(tree,out var model)){
                // 同じ意味モデルを使い、同一のメソッド本体を式ごとに再解析させない。
                model=compilation.GetSemanticModel(tree);
                this.semanticModels.Add(tree,model);
            }
            return model;
        }
        private ISymbol?Symbol(SyntaxNode node)=>this.Model(node).GetSymbolInfo(node,cancellationToken).Symbol;
        public void Report(string name,Unsupported error)=>diagnostics.Add(new(error.Code,error.Message,NativeDiagnosticSeverity.Unsupported,name,Location(error.Node.GetLocation())));

        internal int? OptionalOutputDefault(IMethodSymbol procedure){
            foreach(var overload in procedure.ContainingType.GetMembers(procedure.Name).OfType<IMethodSymbol>()){
                if(overload is not{IsStatic:true,IsGenericMethod:false,DeclaredAccessibility:Accessibility.Internal,
                        ReturnType.SpecialType:SpecialType.System_Int32,Parameters:[var receiver,var control,var value]}
                    ||value is not{RefKind:RefKind.None,HasExplicitDefaultValue:true,ExplicitDefaultValue:int defaultValue}
                    ||value.Name!=procedure.Parameters[2].Name
                    ||receiver.RefKind!=RefKind.None||control.RefKind!=RefKind.None
                    ||!SymbolEqualityComparer.Default.Equals(receiver.Type,procedure.Parameters[0].Type)
                    ||!SymbolEqualityComparer.Default.Equals(control.Type,procedure.Parameters[1].Type)
                    ||!SymbolEqualityComparer.Default.Equals(value.Type,procedure.Parameters[2].Type)
                    ||overload.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is not MethodDeclarationSyntax{
                        ExpressionBody.Expression:InvocationExpressionSyntax{ArgumentList.Arguments:[var first,var second,var third]} call}
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(call),procedure)
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(first.Expression),receiver)
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(second.Expression),control)
                    ||!third.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(third.Expression),value)){continue;}
                return defaultValue;
            }
            return null;
        }

        internal bool SuppressesProcedureRowCount(MethodDeclarationSyntax declaration,IParameterSymbol output)=>
            declaration.Body?.Statements.FirstOrDefault() is ExpressionStatementSyntax{Expression:InvocationExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax access,ArgumentList.Arguments.Count:0} call}
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),output)
                &&this.Symbol(call) is IMethodSymbol{Name:"SuppressRowCountNotification"} method
                &&method.ContainingType.ToDisplayString()=="Seamless.Database.ISqlProcedureControl";

        public ImmutableArray<NativeExpression> ProcedurePrints(MethodDeclarationSyntax declaration,IParameterSymbol output,bool withoutRowCount){
            var firstPrint=0;
            if(withoutRowCount){firstPrint=1;}
            if(declaration.Body is not{Statements.Count:>=2} body||body.Statements[^1] is not ReturnStatementSyntax{Expression:{} returned}
                ||body.Statements.Count<=firstPrint+1
                ||this.Model(returned).GetConstantValue(returned,cancellationToken).Value is not 0){
                throw new Unsupported("NATIVE_SQL_PROCEDURE","PRINT と整数の戻り状態 0 を持つ手続きが必要です。",declaration);
            }
            var values=ImmutableArray.CreateBuilder<NativeExpression>();
            this.procedurePrintOutput=output;
            try{
                foreach(var statement in body.Statements.Skip(firstPrint).SkipLast(1)){
                    if(statement is not ExpressionStatementSyntax{Expression:InvocationExpressionSyntax{
                            Expression:MemberAccessExpressionSyntax access,ArgumentList.Arguments:[var value]} call}
                        ||!SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),output)
                        ||this.Symbol(call) is not IMethodSymbol{Name:"Print"} method
                        ||method.ContainingType.ToDisplayString()!="Seamless.Database.ISqlProcedureOutput"){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","PRINT の呼び出しを復元できません。",statement);
                    }
                    values.Add(this.Expression(value.Expression));
                }
                return values.ToImmutable();
            }finally{this.procedurePrintOutput=null;}
        }

        public ImmutableArray<NativeScalarStatement> ProcedureStatements(MethodDeclarationSyntax declaration,IParameterSymbol output,IParameterSymbol outputArgument){
            if(declaration.Body is not{} body){throw Unexpected(declaration);}
            ILocalSymbol? trackedLine=null;
            this.procedurePrintOutput=output;
            this.procedureOutputArgument=outputArgument;
            try{return body.Statements.Skip(1).SelectMany(ReadChild).ToImmutableArray();}
            finally{this.procedurePrintOutput=null;this.procedureOutputArgument=null;}

            ImmutableArray<NativeScalarStatement> ReadBlock(StatementSyntax statement)=>statement is BlockSyntax block
                ?block.Statements.SelectMany(ReadChild).ToImmutableArray():[Read(statement)];

            IEnumerable<NativeScalarStatement> ReadChild(StatementSyntax statement){
                if(trackedLine is not null&&statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax marker}
                    &&marker.IsKind(SyntaxKind.SimpleAssignmentExpression)&&SymbolEqualityComparer.Default.Equals(this.Symbol(marker.Left),trackedLine)
                    &&Integer(marker.Right) is >0 and <=100000){return [];}
                if(statement is BlockSyntax and not {Statements:[LocalDeclarationStatementSyntax,TryStatementSyntax]}){return ReadBlock(statement);}
                return [Read(statement)];
            }

            NativeScalarStatement Read(StatementSyntax statement){
                switch(statement){
                    case IfStatementSyntax branch:
                        return new NativeScalarIf(this.Condition(branch.Condition),ReadBlock(branch.Statement),
                            branch.Else is{} other?ReadBlock(other.Statement):[]);
                    case ReturnStatementSyntax{Expression:{} returned}:
                        var result=this.Expression(returned);
                        if(result is NativeSqlOperator{Operator:"Coalesce",Operands:[NativeConstantExpression{Value:int} constant,NativeConstantExpression{Value:0}]}){
                            result=constant;
                        }
                        return result is NativeConstantExpression{Value:int status}?new NativeProcedureReturn(status):throw Unexpected(returned);
                    case ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment} when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        &&SymbolEqualityComparer.Default.Equals(this.Symbol(assignment.Left),outputArgument):
                        return new NativeScalarSet(outputArgument.Name,this.Expression(assignment.Right));
                    case ExpressionStatementSyntax{Expression:InvocationExpressionSyntax call}:
                        var args=call.ArgumentList.Arguments;
                        if(IsControl(call,"Print","ISqlProcedureOutput")&&args is [var value]){return new NativeProcedurePrint(this.Expression(value.Expression));}
                        if(IsControl(call,"Execute","ISqlProcedureControl")&&args is [var schema,var name]){
                            return new NativeProcedureExecute(Text(schema.Expression),Text(name.Expression));
                        }
                        if(IsControl(call,"Insert","ISqlProcedureWriter")&&args is [var tableSchema,var table,{
                                Expression:CollectionExpressionSyntax columnList},{Expression:CollectionExpressionSyntax values}]){
                            var schemaName=Text(tableSchema.Expression);
                            var tableName=Text(table.Expression);
                            var columns=columnList.Elements.Select(element=>Text(Element(element))).ToImmutableArray();
                            var relation=this.tables.Values.SingleOrDefault(item=>item.Schema==schemaName&&item.Name==tableName);
                            if(relation is null||columns.IsEmpty||columns.Length!=values.Elements.Count||columns.Distinct(StringComparer.Ordinal).Count()!=columns.Length
                                ||columns.Any(column=>!relation.Columns.Any(item=>item.Name==column))){throw Unexpected(call);}
                            return new NativeProcedureInsert(schemaName,tableName,columns,values.Elements.Select(element=>this.Expression(Element(element))).ToImmutableArray());
                        }
                        break;
                    case BlockSyntax{Statements:[LocalDeclarationStatementSyntax{Declaration.Variables:[var line]},TryStatementSyntax guarded]}:
                        return ReadTry(line,guarded);
                }
                throw Unexpected(statement);
            }

            NativeProcedureTry ReadTry(VariableDeclaratorSyntax line,TryStatementSyntax guarded){
                if(line.Initializer?.Value is not{} initial||Integer(initial)!=1||guarded.Finally is not null
                    ||this.Model(line).GetDeclaredSymbol(line,cancellationToken) is not ILocalSymbol{Type.SpecialType:SpecialType.System_Int32} lineSymbol
                    ||guarded.Block.Statements is not [UsingStatementSyntax{Declaration:null,Expression:InvocationExpressionSyntax enter,Statement:BlockSyntax protectedBody}]
                    ||!IsControl(enter,"EnterTry","ISqlProcedureControl")||enter.ArgumentList.Arguments.Count!=0
                    ||guarded.Catches is not [{Declaration:{} declaration,Filter.FilterExpression:var filter} handler]
                    ||this.Model(declaration.Type).GetTypeInfo(declaration.Type,cancellationToken).Type?.ToDisplayString()!="Seamless.Database.Query.SqlQueryException"
                    ||!filter.IsEquivalentTo(SyntaxFactory.ParseExpression(declaration.Identifier.Text+".Number is 245 or 515 or 547 or 2601 or 2627 or 8114 or 8115 or 8134"))
                    ||handler.Block.Statements.FirstOrDefault() is not LocalDeclarationStatementSyntax{UsingKeyword.RawKind:(int)SyntaxKind.UsingKeyword,
                        Declaration.Variables:[{Initializer.Value:InvocationExpressionSyntax capture}]}
                    ||!IsControl(capture,"EnterCatch","ISqlProcedureControl")||capture.ArgumentList.Arguments is not [var error,var failedLine]
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(error.Expression),this.Model(declaration).GetDeclaredSymbol(declaration,cancellationToken))
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(failedLine.Expression),lineSymbol)
                    ||protectedBody.Statements.Count==0||protectedBody.Statements.Count%2!=0){throw Unexpected(guarded);}
                var steps=ImmutableArray.CreateBuilder<NativeProcedureLine>();
                var previous=1;
                trackedLine=lineSymbol;
                for(var index=0;index<protectedBody.Statements.Count;index+=2){
                    if(protectedBody.Statements[index] is not ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assign}
                        ||!assign.IsKind(SyntaxKind.SimpleAssignmentExpression)||!SymbolEqualityComparer.Default.Equals(this.Symbol(assign.Left),lineSymbol)
                        ||Integer(assign.Right) is not{} position||position<previous||position>100000){throw Unexpected(protectedBody.Statements[index]);}
                    previous=position;
                    steps.Add(new(position,Read(protectedBody.Statements[index+1])));
                }
                trackedLine=null;
                return new(steps.ToImmutable(),handler.Block.Statements.Skip(1).Select(Read).ToImmutableArray());
            }

            bool IsControl(InvocationExpressionSyntax call,string name,string contract)=>call.Expression is MemberAccessExpressionSyntax access
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),output)&&this.Symbol(call) is IMethodSymbol method
                &&method.Name==name&&method.ContainingType.ToDisplayString()=="Seamless.Database."+contract;
            int? Integer(ExpressionSyntax value)=>this.Model(value).GetConstantValue(value,cancellationToken).Value as int?;
            string Text(ExpressionSyntax value)=>this.Model(value).GetConstantValue(value,cancellationToken).Value as string??throw Unexpected(value);
            static ExpressionSyntax Element(CollectionElementSyntax element)=>element is ExpressionElementSyntax item?item.Expression:throw Unexpected(element);
            static Unsupported Unexpected(SyntaxNode node)=>new("NATIVE_SQL_PROCEDURE","書き込み手続きの文または式を SQL Server に復元できません。",node);
        }

        // Tables と [Key] で書いた行の生成された Key(IRecord<キーの型> の Key)。それ以外の行では null。
        private static IPropertySymbol? RecordKey(INamedTypeSymbol record){
            var contract=record.AllInterfaces.FirstOrDefault(static item=>item.OriginalDefinition.ToDisplayString()=="Seamless.Collections.IRecord<TKey>");
            if(contract is null){return null;}
            return record.GetMembers("Key").OfType<IPropertySymbol>().FirstOrDefault(key=>!key.IsStatic&&SymbolEqualityComparer.Default.Equals(key.Type,contract.TypeArguments[0]));
        }

        public void AddTable(IPropertySymbol property,INamedTypeSymbol tableType,string path){
            var record=(INamedTypeSymbol)tableType.TypeArguments[^1];
            // [行のキー] Tables と [Key] で書いた行は、生成された Key(キーの型)を持つ。Key は列ではなく、キーの型の列(行の同じ名前の列)が主キー。
            var recordKey=RecordKey(record);
            var columns=record.GetMembers().Where(m=>!m.IsStatic&&!SymbolEqualityComparer.Default.Equals(m,recordKey)&&((m is IPropertySymbol p&&!p.IsIndexer&&p.DeclaredAccessibility==Accessibility.Public)||(m is IFieldSymbol f&&!f.IsImplicitlyDeclared&&f.DeclaredAccessibility==Accessibility.Public))).Select(m=>{
                ITypeSymbol type;NullableAnnotation nullable;
                if(m is IPropertySymbol p){type=p.Type;nullable=p.NullableAnnotation;}else{var f=(IFieldSymbol)m;type=f.Type;nullable=f.NullableAnnotation;}
                var imported=SqlColumnDeclarations.Read(m,compilation);
                if(imported?.IsSynthetic==true){return null;}
                var name=DatabaseSqlNames.Of(m);
                this.columns[m]=name;
                int?logicalLength=null;
                if(type.SpecialType==SpecialType.System_String&&imported is { MaximumLength:>0 }){logicalLength=imported.MaximumLength;}
                var collation=m.GetAttributes().FirstOrDefault(attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.CollationAttribute");
                var actual=type is INamedTypeSymbol nullableType&&nullableType.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T
                    ?nullableType.TypeArguments[0]:type;
                var fixedDecimal=SqlServer.Types.FixedDecimal.ReadFormat(actual,compilation);
                return new NativeColumn(name,TypeName(type),IsNullable(type,nullable)){
                    MemberName=m.Name,LogicalMaximumLength=logicalLength,
                    FixedDecimalPrecision=fixedDecimal?.Precision,FixedDecimalScale=fixedDecimal?.Scale,
                    SourceSqlTypeName=SqlServer.Types.FixedDecimal.IsType(actual)?"decimal":actual.ToDisplayString() switch{
                        "Microsoft.SqlServer.Types.SqlHierarchyId"=>"hierarchyid",
                        "Microsoft.SqlServer.Types.SqlGeometry"=>"geometry",
                        "Microsoft.SqlServer.Types.SqlGeography"=>"geography",
                        "Seamless.Database.SqlXmlValue"=>"xml",
                        "Seamless.Database.SqlServer.Types.Bit"=>"bit",
                        "Seamless.Database.SqlServer.Types.Money"=>"money",
                        "Seamless.Database.SqlServer.Types.SmallMoney"=>"smallmoney",
                        _=>imported?.SqlTypeName
                    },
                    SourceCollation=collation?.ConstructorArguments[0].Value as string??imported?.Collation
                };
            }).OfType<NativeColumn>().ToImmutableArray();
            if(columns.Length==0){throw new Unsupported("NATIVE_TABLE_COLUMNS","The table record has no public columns.",property.DeclaringSyntaxReferences[0].GetSyntax());}
            var keys=ImmutableArray.CreateBuilder<string>();
            if(tableType.TypeArguments.Length==2){
                var syntax=(property.PartialImplementationPart??property).DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
                var lambda=syntax.DescendantNodes().OfType<LambdaExpressionSyntax>().FirstOrDefault();
                if(lambda is null){throw new Unsupported("NATIVE_PRIMARY_KEY","A source key selector is required.",syntax);}
                IEnumerable<ExpressionSyntax>parts;
                if(lambda.Body is BaseObjectCreationExpressionSyntax creation&&creation.ArgumentList is not null){parts=creation.ArgumentList.Arguments.Select(a=>a.Expression);}
                else if(lambda.Body is MemberAccessExpressionSyntax direct){parts=[direct];}
                else{throw new Unsupported("NATIVE_PRIMARY_KEY","Only direct record-column key selectors are supported.",lambda);}
                var synthetic=false;
                foreach(var part in parts){
                    if(part is not MemberAccessExpressionSyntax member||this.Symbol(member) is not{}symbol){throw new Unsupported("NATIVE_PRIMARY_KEY","Computed primary keys require an explicit SQL expression mapping.",part);}
                    if(recordKey is not null&&SymbolEqualityComparer.Default.Equals(symbol,recordKey)){
                        // 生成された表のプロパティの row=>row.Key。キーの型の列と同じ名前の行の列が主キー。
                        foreach(var keyColumn in recordKey.Type.GetMembers().OfType<IPropertySymbol>().Where(static p=>!p.IsStatic&&p.DeclaredAccessibility==Accessibility.Public)){
                            var column=record.GetMembers(keyColumn.Name).OfType<IPropertySymbol>().FirstOrDefault();
                            if(SqlColumnDeclarations.Read(column,compilation)?.IsSynthetic==true){synthetic=true;continue;}
                            if(column is null||!this.columns.TryGetValue(column,out var name)){throw new Unsupported("NATIVE_PRIMARY_KEY","The generated key column is not an exported column.",part);}
                            keys.Add(name);
                        }
                        continue;
                    }
                    if(this.columns.TryGetValue(symbol,out var key)){keys.Add(key);}
                    else if(SqlColumnDeclarations.Read(symbol,compilation)?.IsSynthetic==true){synthetic=true;}
                    else{throw new Unsupported("NATIVE_PRIMARY_KEY","The key selector does not reference an exported column.",part);}
                }
                if(keys.Count==0&&!synthetic){throw new Unsupported("NATIVE_PRIMARY_KEY","The key selector cannot be reduced to record columns.",lambda);}
            }
            // [名前] 表の名前は表のプロパティ(行型の SqlName を写したもの)、スキーマはスキーマ型の名前。
            string? rules;
            try{
                rules=DatabaseSqlNames.SqlTableRules(record,compilation,tableProperties);
            }catch(FormatException error)when(record.DeclaringSyntaxReferences.FirstOrDefault() is{} source){
                throw new Unsupported("NATIVE_TABLE_RULE",error.Message,source.GetSyntax(cancellationToken));
            }
            this.tables.Add(property,new(Schema(property.ContainingType),DatabaseSqlNames.TableName(property),property.ToDisplayString(),columns,keys.Distinct(StringComparer.Ordinal).ToImmutableArray()){
                SourceFeatures=rules,
            });
            this.tablesByPath[path]=this.tables[property];
        }

        internal IReadOnlyDictionary<string,NativeTable> TablePaths=>this.tablesByPath;
        internal bool TryReadColumnName(ISymbol member,out string column)=>this.columns.TryGetValue(member,out column!);

        // 関数の戻りの行の、[MaxLength(n)] を付けた列の n。
        private static int? FunctionColumnLength(ITypeSymbol row,IParameterSymbol parameter)=>
            row.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault() is{} column?DatabaseSqlNames.DeclaredTextLength(column):null;

        // 長さの決まった文字の列へ入れる値から、長さを確かめる呼び出しを外す。SQL は列の型で止まるので、C# も同じ型と長さで止まることを先に確かめる。
        private ExpressionSyntax WithoutLengthCheck(ExpressionSyntax source,string? declared,string column,SyntaxNode at){
            if(declared is null){return source;}
            var parsed=SqlRoutineType.Parse(declared);
            var (type,width)=parsed.Storage switch{
                SqlColumnStorage.VarChar or SqlColumnStorage.Char or SqlColumnStorage.NVarChar or SqlColumnStorage.NChar=>(parsed.Storage.ToString().ToLowerInvariant(),parsed.Length??1),
                SqlColumnStorage.SysName=>("nvarchar",128),
                _=>("",-1)
            };
            if(width<0){return source;}
            while(source is ParenthesizedExpressionSyntax parentheses){source=parentheses.Expression;}
            if(this.Function(source,"ConversionFunctions") is{Name:"FitString",Arguments:var arguments}){
                if(type=="nvarchar"&&arguments is [var text,var limit]&&this.ConstantOf(limit) is int length&&length==width){return text;}
                if(type!="nvarchar"&&arguments is [var sized,var name,var size,var collation]&&this.ConstantOf(name) is string named&&named==type
                    &&this.ConstantOf(size) is int fitted&&fitted==width&&this.CollationOf(collation) is not null){return sized;}
            }else if(this.Model(source).GetConstantValue(source,cancellationToken) is{HasValue:true,Value:var known}&&(known is null||known is string{Length:var size}&&size<=width
                &&(type=="nvarchar"||type=="varchar"&&known is string plain&&!plain.AsSpan().ContainsAnyExceptInRange('\0','\x7F')))){
                return source;
            }
            var check=type=="nvarchar"?FormattableString.Invariant($"FitString(値,{width})"):FormattableString.Invariant($"FitString(値,\"{type}\",{width},SqlCollation.Get(照合順序))");
            throw new Unsupported("NATIVE_UNSUPPORTED_PROJECTION",$"{type}({width.ToString(global::System.Globalization.CultureInfo.InvariantCulture)}) の列 {column} へ入れる値は、ConversionFunctions.{check} で長さを確かめてください。",at);
        }

        public ExpressionSyntax Body(MethodDeclarationSyntax method){
            if(method.ExpressionBody is not null){return method.ExpressionBody.Expression;}
            if(method.Body?.Statements is [ReturnStatementSyntax{Expression:{}expression}]){return expression;}
            throw new Unsupported("NATIVE_UNSUPPORTED_BODY","This method body is not yet supported for SQL generation.",method);
        }
        public (ExpressionSyntax Body,NativeConditionalAssignment? Assignment,bool ExecuteAsOwner) ProcedureBody(MethodDeclarationSyntax declaration,IMethodSymbol method){
            if(declaration.Body?.Statements is [var guard,ReturnStatementSyntax{Expression:{} result}]&&this.IsOwnerGuard(guard)){
                return (result,null,true);
            }
            if(declaration.Body?.Statements is [IfStatementSyntax{Else:null} branch,ReturnStatementSyntax{Expression:{} body}]){
                var statement=branch.Statement;
                if(statement is BlockSyntax{Statements:[var only]}){statement=only;}
                if(statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}&&assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    &&this.Symbol(assignment.Left) is IParameterSymbol{Ordinal:>0} parameter&&SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol,method)){
                    return (body,new(parameter.Name,this.Condition(branch.Condition),this.Expression(assignment.Right)),false);
                }
                throw new Unsupported("NATIVE_SQL_PROCEDURE","IF 本体は既存の引数への単一代入に限ります。",branch);
            }
            return (this.Body(declaration),null,false);
        }
        public ExpressionSyntax Body(PropertyDeclarationSyntax property){
            if(property.ExpressionBody is not null){return property.ExpressionBody.Expression;}
            var getter=property.AccessorList?.Accessors.SingleOrDefault(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
            if(getter?.ExpressionBody is not null){return getter.ExpressionBody.Expression;}
            if(getter?.Body?.Statements is [ReturnStatementSyntax{Expression:{}expression}]){return expression;}
            throw new Unsupported("NATIVE_UNSUPPORTED_BODY","This property body is not yet supported for SQL generation.",property);
        }

        public NativeQuery Query(ExpressionSyntax expression){
            if(expression is ParenthesizedExpressionSyntax parenthesized){return this.Query(parenthesized.Expression);}
            // 実行時の校正条件から独立した元の問い合わせを SQL の定義として復元する。
            if(expression is ConditionalExpressionSyntax{Condition:InvocationExpressionSyntax condition} choice
                &&this.Symbol(condition) is IMethodSymbol{IsStatic:true,Name:"__ChooseExpandedPredicate",DeclaringSyntaxReferences:[var generated]}
                    selector
                &&SymbolEqualityComparer.Default.Equals(selector.ContainingType,databaseType)
                &&generated.SyntaxTree.FilePath.EndsWith(".Container.g.cs",StringComparison.Ordinal)
                &&condition.ArgumentList.Arguments is [_,{Expression:LiteralExpressionSyntax{Token.Value:string}}]){
                return this.Query(choice.WhenFalse);
            }
            if(this.recursiveSource is{} recursive&&SymbolEqualityComparer.Default.Equals(this.Symbol(expression),recursive.Parameter)){
                return new(null,[]){RecursiveSourceColumns=recursive.Columns};
            }
            if(this.TrySingleton(expression) is{} value){return new(null,[]){Singleton=value};}
            if(this.WorkRows(expression) is{} work){return new(work,[]);}
            // 結果セットは、行を読み終えるために通しているだけ。中の行をそのまま問い合わせとして読む。
            if(expression is MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Rows",Expression:{} described}&&this.ResultParts(described) is var (_,inside)){return this.Query(inside);}
            if(this.Symbol(expression) is IPropertySymbol property){
                if(this.tables.TryGetValue(property,out var table)){return new(this.Read(table),[]);}
                // ビュー・関数の本体の q.X(生成される入口の表)は、同じ名前の表。
                if(this.ReaderPrefixes.TryGetValue(property.ContainingType,out var prefix)&&this.tablesByPath.TryGetValue(prefix+property.Name,out var readerTable)){return new(this.Read(readerTable),[]);}
                // 別のビュー(拡張プロパティ)の参照は、その本体を展開する。
                if(property.ContainingType.IsExtension&&property.GetMethod is{} getter&&property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is PropertyDeclarationSyntax view){
                    if(!this.queryExpansions.Add(getter)){throw new Unsupported("NATIVE_RECURSIVE_QUERY","Recursive source expansion is unsupported.",expression);}
                    try{return this.Query(this.Body(view));}finally{this.queryExpansions.Remove(getter);}
                }
            }
            if(expression is not InvocationExpressionSyntax invocation||this.Symbol(invocation) is not IMethodSymbol method){throw new Unsupported("NATIVE_UNSUPPORTED_QUERY","Expected a table or a supported LINQ call.",expression);}
            var owner=(method.ReducedFrom??method).ContainingType.ToDisplayString();
            if((owner is "Seamless.Database.SqlServer.Functions.XmlFunctions" or "Seamless.Database.SqlServer.Functions.SqlProjection")
                &&method.Name=="ProjectRows"&&method.ReducedFrom is null
                &&invocation.ArgumentList.Arguments is [var sourceRows,{Expression:LambdaExpressionSyntax projection}]){
                var input=this.Query(sourceRows.Expression);
                if(owner.EndsWith(".XmlFunctions",StringComparison.Ordinal)&&!input.Stages.Any(static stage=>stage is NativeXmlApply)){
                    throw new Unsupported("NATIVE_XML_APPLY","XML 節の射影には XML APPLY が必要です。",invocation);
                }
                var select=new NativeSelect(this.Project(projection,null));
                var rows=input with{Stages=input.Stages.Add(select)};
                if(!ReturnsSet(method)&&!HasUniqueRows(rows)){this.repeatedRows.Add(select);}
                return rows;
            }
            if(owner=="Seamless.Database.SqlServer.Functions.SqlTop"&&invocation.ArgumentList.Arguments is [var limitedRows,var limit,..]){
                var input=this.Query(limitedRows.Expression);
                var order=invocation.ArgumentList.Arguments.Skip(2).Select(argument=>{
                    if(argument.Expression is not TupleExpressionSyntax{Arguments:[{Expression:LambdaExpressionSyntax key},var direction,var collation]}
                        ||this.Model(direction.Expression).GetConstantValue(direction.Expression,cancellationToken).Value is not bool descending){
                        throw new Unsupported("NATIVE_UNSUPPORTED_LINQ","並べ替えの指定を読み取れません。",argument);
                    }
                    var value=this.Lambda(key);
                    return new NativeOrdering(this.CollationOf(collation.Expression) is{} name&&value is not NativeColumnExpression?Collated(value,name):value,descending);
                }).ToImmutableArray();
                var limited=input.Stages.Add(new NativeLimit(this.Expression(limit.Expression),method.Name=="TakePercent",order));
                // 集合を返すなら、重なりうる行から取った後の重なりを除く。列挙を返すなら、重なりを残す。
                return input with{Stages=ReturnsSet(method)&&this.MayRepeat(input)?limited.Add(this.Distinct(method.TypeArguments[0],invocation)):limited};
            }
            if(this.recursiveSource is not null&&owner=="Seamless.Database.SqlServer.Functions.SqlRecursiveCte"&&method.Name=="CrossJoin"
                &&method.ReducedFrom is null&&invocation.ArgumentList.Arguments is [var leftRows,
                    {Expression:ParenthesizedLambdaExpressionSyntax{ParameterList.Parameters.Count:0,ExpressionBody:{} rightRows}}]){
                var left=this.Query(leftRows.Expression);
                var crossed=new NativeJoin(this.Query(rightRows),[],false);
                if(!ReturnsSet(method)){this.repeatedRows.Add(crossed);}
                return left with{Stages=left.Stages.Add(crossed)};
            }
            if(owner=="Seamless.Database.SqlServer.Functions.SqlRollup"&&method.Name=="Group"
                &&invocation.ArgumentList.Arguments is [var source,var rollupKeyCount,{Expression:LambdaExpressionSyntax{ExpressionBody:{} keyRow}}]
                &&this.Model(rollupKeyCount.Expression).GetConstantValue(rollupKeyCount.Expression,cancellationToken).Value is int length
                &&RowValues(keyRow) is{Count:>0} keyValues&&length==keyValues.Count){
                var query=this.Query(source.Expression);
                var keys=keyValues.Select(this.GroupKey).ToImmutableArray();
                if(keys.Any(static key=>key is not NativeColumnExpression)||keys.Distinct().Count()!=length){
                    throw new Unsupported("NATIVE_GROUP","ROLLUP には互いに異なる列を指定してください。",invocation);
                }
                return query with{Stages=query.Stages.Add(new NativeGroup(keys,Rollup:true))};
            }
            if(owner=="Seamless.Database.SqlServer.Functions.SecurityFunctions"&&method.Name=="RestoreTemporalAsOf"&&
                invocation.ArgumentList.Arguments is [var tableSource,var timestamp]){
                var query=this.Query(tableSource.Expression);
                if(query.Table is null||query.Stages.Length!=0||query.SystemTimeAsOf is not null||
                    this.Expression(timestamp.Expression) is not NativeParameterExpression parameter){
                    throw new Unsupported("NATIVE_TEMPORAL_SOURCE","AS OF には物理表と日時引数が必要です。",invocation);
                }
                return query with{SystemTimeAsOf=parameter};
            }
            // Seamless.Linq.Set は集合の演算で、Select は結果の重複を除く(SELECT DISTINCT)。それ以外は System.Linq と同じ。
            var setOperation=owner=="Seamless.Linq.Set";
            var enumerableOperation=owner=="System.Linq.Enumerable";
            if(enumerableOperation&&method.Name=="AsEnumerable"){
                return this.Query(method.ReducedFrom is null?invocation.ArgumentList.Arguments[0].Expression:((MemberAccessExpressionSyntax)invocation.Expression).Expression);
            }
            if(owner is "System.Linq.Enumerable" or "Seamless.Linq.Enumerable"&&method.Name=="Concat"&&(invocation switch{
                    {ArgumentList.Arguments:[var leading,var trailing]}=>((ExpressionSyntax,ExpressionSyntax)?)(leading.Expression,trailing.Expression),
                    {Expression:MemberAccessExpressionSyntax receiver,ArgumentList.Arguments:[var trailing]}=>(receiver.Expression,trailing.Expression),
                    _=>null
                }) is var (first,second)){
                var left=SetBranch(this.Query(first),"Concat",right:false,invocation);
                var concat=new NativeSetOperation(SetBranch(this.Query(second),"Concat",right:true,invocation),"Concat");
                this.repeatedRows.Add(concat);
                return left with{Stages=left.Stages.Add(concat)};
            }
            if(setOperation&&method.Name=="LeftJoinPairsWithPrimaryKey"&&method.ReducedFrom is null&&
                invocation.ArgumentList.Arguments is [var leftInput,var rightInput,var outerKey,var innerKey,var keyFactory,var site]&&
                invocation.ArgumentList.Arguments.All(static argument=>argument.NameColon is null)){
                var left=this.Query(leftInput.Expression);
                var right=this.Query(rightInput.Expression);
                var leftKeys=this.JoinKeys(outerKey.Expression);
                var rightKeys=this.JoinKeys(innerKey.Expression);
                // 右表の生成キーへ値をそのまま渡すとき、ハッシュ結合と主キー探索を同じ SQL の結合で表せる。
                if(leftKeys is not [var leftKey]||rightKeys is not [NativeColumnExpression{OuterDepth:0} rightKey]||
                    right is not{Table.PrimaryKey:[var primaryKey],Stages.Length:0}||rightKey.Name!=primaryKey||
                    !this.IsGeneratedLookupKey(method,keyFactory.Expression)||
                    this.Model(site.Expression).GetConstantValue(site.Expression,cancellationToken).Value is not string label||string.IsNullOrWhiteSpace(label)){
                    throw new Unsupported("NATIVE_JOIN","主キー探索の外部結合は、右表の生成済み単一整数主キーとの等値結合に限ります。",invocation);
                }
                return left with{Stages=left.Stages.Add(new NativeJoin(right,[new(leftKey,rightKey)],true))};
            }
            // 拡張の書き方 左.Join(右,…) と、静的な書き方 Enumerable.Join(左,右,…) を、同じように読む。
            if((setOperation||enumerableOperation&&method.Name is "Join" or "LeftJoin")&&this.RowCall(invocation,method) is var (joinSource,joinArguments)
                &&(method.Name is "JoinPairs" or "LeftJoinPairs"&&joinArguments.Length==3
                    ||method.Name is "Join" or "LeftJoin"&&joinArguments is [_,_,_,{Expression:LambdaExpressionSyntax result}]&&TupleOfParameters(result))
                &&(setOperation||this.GroupsLikeSql(joinArguments[1].Expression)&&this.GroupsLikeSql(joinArguments[2].Expression))){
                var other=joinArguments[0];
                var leftKey=joinArguments[1];
                var rightKey=joinArguments[2];
                var left=this.Query(joinSource);
                var rightSource=method.Name=="LeftJoin"?this.UnwrapNullableSource(other.Expression):other.Expression;
                var right=this.Query(rightSource);
                var leftKeys=this.JoinKeys(leftKey.Expression);
                var rightKeys=this.JoinKeys(rightKey.Expression,unwrapRow:rightSource!=other.Expression);
                if(leftKeys.Length!=rightKeys.Length){throw new Unsupported("NATIVE_JOIN","結合キーの列数が一致しません。",invocation);}
                var keys=leftKeys.Zip(rightKeys,static(a,b)=>new NativeJoinKey(a,b)).ToImmutableArray();
                var joined=new NativeJoin(right,keys,method.Name is "LeftJoin" or "LeftJoinPairs");
                if(this.MayRepeat(left)||this.MayRepeat(right)){this.repeatedRows.Add(joined);}
                return left with{Stages=left.Stages.Add(joined)};
            }
            // 表と関係代入用の表が公開する Where を SQL のフィルターへ変換する。
            var tableOperation=method is{IsStatic:false,ReducedFrom:null,Name:"Where"}&&
                (method.ContainingType.OriginalDefinition.Name is "Table" or "Relation")&&
                method.ContainingType.OriginalDefinition.ContainingNamespace.ToDisplayString()=="Seamless.Database";
            if((setOperation||enumerableOperation)&&method.Name=="SelectMany"&&this.RowCall(invocation,method) is (var outerRows,[{Expression:LambdaExpressionSyntax perRow}])){
                if(this.TryXmlApply(perRow) is{} apply){
                    var left=this.Query(outerRows);
                    return left with{Stages=left.Stages.Add(apply)};
                }
                if(perRow.ExpressionBody is{} pairs&&this.RowOperation(pairs,"Select") is var (innerRows,pair)&&this.TupleMatches(perRow,pair)){
                    var left=this.Query(outerRows);
                    var right=this.Query(innerRows);
                    var crossed=new NativeJoin(right,[],false);
                    if(this.MayRepeat(left)||this.MayRepeat(right)){this.repeatedRows.Add(crossed);}
                    return left with{Stages=left.Stages.Add(crossed)};
                }
                if(this.TryOuterJoin(perRow) is{} outer){
                    var left=this.Query(outerRows);
                    var joined=outer();
                    if(this.MayRepeat(left)||this.MayRepeat(joined.Right)){this.repeatedRows.Add(joined);}
                    return left with{Stages=left.Stages.Add(joined)};
                }
            }
            if((setOperation||enumerableOperation)&&method.Name=="GroupBy"&&this.RowCall(invocation,method) is (var groupedRows,[{Expression:LambdaExpressionSyntax{ExpressionBody:{} key} keySelector}])
                &&(setOperation||this.GroupsLikeSql(keySelector))){
                var input=this.Query(groupedRows);
                var keys=key is TupleExpressionSyntax tuple?tuple.Arguments.Select(a=>this.GroupKey(a.Expression)).ToImmutableArray()
                    :ImmutableArray.Create(this.GroupKey(key));
                return input with{Stages=input.Stages.Add(new NativeGroup(keys))};
            }
            if(setOperation&&method.ReducedFrom is not null&&invocation.Expression is MemberAccessExpressionSyntax operation){
                var args=invocation.ArgumentList.Arguments;
                if(method.Name is "Union" or "Except" or "Intersect"&&args is [var branch]){
                    var left=this.Query(operation.Expression);var right=this.Query(branch.Expression);
                    var setOperator=method.Name;
                    left=SetBranch(left,setOperator,right:false,invocation);
                    var stage=new NativeSetOperation(SetBranch(right,setOperator,right:true,invocation),setOperator);
                    return left with{Stages=left.Stages.Add(stage)};
                }
            }
            if(owner is "System.Linq.Enumerable" or "Seamless.Linq.Enumerable"||setOperation&&method.Name is "Where" or "Select" or "Distinct"||tableOperation){
                var arguments=invocation.ArgumentList.Arguments.Select(a=>a.Expression).ToArray();
                ExpressionSyntax input;
                if((method.ReducedFrom is not null||tableOperation)&&invocation.Expression is MemberAccessExpressionSyntax member){input=member.Expression;}
                else{if(arguments.Length==0){throw new Unsupported("NATIVE_UNSUPPORTED_QUERY","LINQ input is missing.",invocation);}input=arguments[0];arguments=arguments[1..];}
                var query=this.Query(input);
                var singletonRow=IsSingleValue(query)
                    &&arguments.FirstOrDefault() is LambdaExpressionSyntax lambda&&Parameters(lambda) is [var parameter]
                    ?this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken):null;
                if(singletonRow is not null){this.singletonRows.Add(singletonRow);}
                try{
                    NativeQueryStage stage=method.Name switch{
                        "Where" when arguments.Length==1&&Grouping(query) is{} having&&arguments[0] is LambdaExpressionSyntax groups=>
                            new NativeFilter(this.ReadProjection(groups,having,this.Condition)),
                        "Where" when arguments.Length==1=>new NativeFilter(this.ConditionLambda(arguments[0])),
                        "Select" when arguments.Length==1=>new NativeSelect(this.Project(arguments[0],Grouping(query))),
                        "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" when arguments.Length==1=>
                            new NativeOrder(new(this.Lambda(arguments[0]),method.Name.EndsWith("Descending",StringComparison.Ordinal)),method.Name.StartsWith("Then",StringComparison.Ordinal)),
                        "Take" when arguments.Length==1&&this.Model(arguments[0]).GetConstantValue(arguments[0]).Value is int count=>new NativeTake(Math.Max(count,0)),
                        "Distinct" when arguments.Length==0=>new NativeDistinct(),
                        "Count" or "LongCount" or "Sum" or "Min" or "Max" or "Average" when arguments.Length<=1=>
                            new NativeAggregate(method.Name,arguments.Length==1?this.Lambda(arguments[0]):null),
                        _=>throw new Unsupported("NATIVE_UNSUPPORTED_LINQ","Unsupported LINQ operation or overload: "+method.ToDisplayString(),invocation)
                    };
                    if(stage is NativeDistinct){
                        return HasUniqueRows(query)?query:query with{Stages=query.Stages.Add(this.Distinct(method.TypeArguments[0],invocation))};
                    }
                    var output=stage is NativeSelect select?NativeExpressionMap.SelectGroups(query,select.Columns):query with{Stages=query.Stages.Add(stage)};
                    if(stage is not NativeSelect||HasUniqueRows(output)){return output;}
                    if(!ReturnsSet(method)){this.repeatedRows.Add(output.Stages[^1]);return output;}
                    return output with{Stages=output.Stages.Add(this.Distinct(method.TypeArguments[1],invocation))};
                }finally{if(singletonRow is not null){this.singletonRows.Remove(singletonRow);}}
            }
            if(invocation.ArgumentList.Arguments.Count==0&&method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is MethodDeclarationSyntax helper){
                if(!this.queryExpansions.Add(method)){throw new Unsupported("NATIVE_RECURSIVE_QUERY","Recursive source expansion is unsupported.",invocation);}
                try{return this.Query(this.Body(helper));}finally{this.queryExpansions.Remove(method);}
            }
            throw new Unsupported("NATIVE_UNSUPPORTED_CALL","The call cannot be translated: "+method.ToDisplayString(),invocation);
        }

        // 行の演算の、元の行と残りの引数。拡張の書き方と静的な書き方の両方を読む。
        private (ExpressionSyntax Rows,ArgumentSyntax[] Arguments)? RowCall(InvocationExpressionSyntax call,IMethodSymbol method){
            var arguments=call.ArgumentList.Arguments;
            if(arguments.Any(static argument=>argument.NameColon is not null)){return null;}
            if(method.ReducedFrom is not null){return call.Expression is MemberAccessExpressionSyntax member?(member.Expression,[..arguments]):null;}
            return arguments.Count>0?(arguments[0].Expression,[..arguments.Skip(1)]):null;
        }
        private (ExpressionSyntax Rows,LambdaExpressionSyntax Lambda)? RowOperation(ExpressionSyntax expression,string name)=>
            this.Plain(expression) is InvocationExpressionSyntax call&&this.Symbol(call) is IMethodSymbol method&&method.Name==name
                &&(method.ReducedFrom??method).ContainingType.ToDisplayString() is "Seamless.Linq.Set" or "System.Linq.Enumerable"
                &&this.RowCall(call,method) is (var rows,[{Expression:LambdaExpressionSyntax lambda}])?(rows,lambda):null;

        // .NET の等値で比べるキーが、SQL の = と同じ組を作るか。文字は、照合順序で揃えたキーだけ。
        private bool GroupsLikeSql(ExpressionSyntax selector){
            return selector is LambdaExpressionSyntax{ExpressionBody:{} body}&&Matches(body);

            bool Matches(ExpressionSyntax key){
                if(key is TupleExpressionSyntax tuple){return tuple.Arguments.All(item=>Matches(item.Expression));}
                if(this.Symbol(key) is IMethodSymbol{ContainingType:{} type} method){
                    if(type.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SqlJoinKey"&&method.Name=="Of"){
                        return ((InvocationExpressionSyntax)key).ArgumentList.Arguments.All(item=>Matches(item.Expression));
                    }
                    if(type.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SqlCollation"&&method.Name=="GroupKey"){return true;}
                }
                return this.Model(key).GetTypeInfo(key,cancellationToken).Type is{IsValueType:true};
            }
        }

        private static bool IsIntegralJoinKey(ITypeSymbol type)=>
            UnwrapNullable(type).SpecialType is SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64;

        private bool IsGeneratedLookupKey(IMethodSymbol method,ExpressionSyntax expression){
            if(method.TypeArguments is not [_,INamedTypeSymbol row,var keyType,var value]||!IsIntegralJoinKey(value)||
                RecordKey(row) is not{DeclaringSyntaxReferences:[var key]} recordKey||
                !SymbolEqualityComparer.Default.Equals(recordKey.Type,keyType)||
                expression is not LambdaExpressionSyntax{ExpressionBody:BaseObjectCreationExpressionSyntax{Initializer:null,
                    ArgumentList.Arguments:[{Expression:IdentifierNameSyntax argument}]} creation} lambda||Parameters(lambda) is not [var parameter]||
                this.Symbol(creation) is not IMethodSymbol{DeclaringSyntaxReferences:[var constructor]} factory||
                !SymbolEqualityComparer.Default.Equals(factory.ContainingType,keyType)||
                constructor.SyntaxTree!=key.SyntaxTree||!key.SyntaxTree.FilePath.EndsWith(".Record.g.cs",StringComparison.Ordinal)){
                return false;
            }
            return SymbolEqualityComparer.Default.Equals(this.Symbol(argument),this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken));
        }

        private int? TrySingleton(ExpressionSyntax expression){
            var element=expression switch{
                ArrayCreationExpressionSyntax{Initializer.Expressions:[var item]}
                    when this.Model(expression).GetTypeInfo(expression,cancellationToken).Type is IArrayTypeSymbol{Rank:1,ElementType.SpecialType:SpecialType.System_Int32}=>item,
                InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:var item}]}
                    when this.Symbol(expression) is IMethodSymbol{Name:"Of",TypeArguments:[{SpecialType:SpecialType.System_Int32}],ContainingType:{} owner}
                        &&owner.ToDisplayString()=="Seamless.Linq.Set"=>item,
                _=>null
            };
            if(element is null){return null;}
            return this.Model(element).GetConstantValue(element,cancellationToken).Value as int?;
        }

        private static ParameterSyntax[] Parameters(LambdaExpressionSyntax lambda)=>lambda switch{
            SimpleLambdaExpressionSyntax simple=>[simple.Parameter],
            ParenthesizedLambdaExpressionSyntax multiple=>multiple.ParameterList.Parameters.ToArray(),
            _=>[]
        };

        private bool TupleOfParameters(LambdaExpressionSyntax lambda){
            var parameters=Parameters(lambda);
            return parameters.Length==2&&TupleMatches(lambda,parameters[0],parameters[1]);
        }

        private bool TupleMatches(LambdaExpressionSyntax outer,LambdaExpressionSyntax inner){
            var first=Parameters(outer);var second=Parameters(inner);
            return first.Length==1&&second.Length==1&&TupleMatches(inner,first[0],second[0]);
        }

        private bool TupleMatches(LambdaExpressionSyntax lambda,ParameterSyntax left,ParameterSyntax right){
            ExpressionSyntax? body=lambda.ExpressionBody;
            while(body is CastExpressionSyntax cast){body=cast.Expression;}
            return body is TupleExpressionSyntax{Arguments:[var first,var second]}
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(first.Expression),this.Model(left).GetDeclaredSymbol(left,cancellationToken))
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(second.Expression),this.Model(right).GetDeclaredSymbol(right,cancellationToken));
        }

        // 等号で結べない左外部結合：左.SelectMany(l=>DefaultIfEmpty(右.Select(r=>(l,r)).Where(条件),(l,null)))
        private Func<NativeJoin>? TryOuterJoin(LambdaExpressionSyntax lambda){
            if(Parameters(lambda) is not [var left]||lambda.ExpressionBody is not{} body||this.EnumerableCall(body) is not{Name:"DefaultIfEmpty",Arguments:[var matched,var fallback]}
                ||Bare(fallback) is not TupleExpressionSyntax{Arguments:[var row,var none]}||!this.IsNullLiteral(none.Expression)
                ||!SymbolEqualityComparer.Default.Equals(this.Symbol(row.Expression),this.Model(left).GetDeclaredSymbol(left,cancellationToken))){return null;}
            var conditions=new List<LambdaExpressionSyntax>();
            while(this.RowOperation(matched,"Where") is var (filtered,condition)){
                conditions.Insert(0,condition);
                matched=filtered;
            }
            if(this.RowOperation(matched,"Select") is not var (rows,pair)||!this.TupleMatches(lambda,pair)||conditions.Count==0){return null;}
            return()=>new(this.Query(rows),[],true){On=conditions.Select(this.ConditionLambda).Aggregate(static(first,second)=>new NativeBinaryExpression("&&",first,second))};

            ExpressionSyntax Bare(ExpressionSyntax value){
                while(this.Plain(value) is CastExpressionSyntax cast){value=cast.Expression;}
                return this.Plain(value);
            }
        }

        private NativeXmlApply? TryXmlApply(LambdaExpressionSyntax lambda){
            if(Parameters(lambda) is not [var left]||lambda.ExpressionBody is not InvocationExpressionSyntax body){return null;}
            var leftSymbol=this.Model(left).GetDeclaredSymbol(left,cancellationToken);
            var outer=this.Symbol(body) is IMethodSymbol{IsStatic:true,Name:"DefaultIfEmpty"} defaults
                &&defaults.ContainingType.ToDisplayString()=="System.Linq.Enumerable";
            if(outer){
                if(body.ArgumentList.Arguments is not [{Expression:InvocationExpressionSyntax select},var fallback]
                    ||Unwrap(fallback.Expression) is not TupleExpressionSyntax{Arguments:[var leftFallback,var rightFallback]}
                    ||!SymbolEqualityComparer.Default.Equals(this.Symbol(leftFallback.Expression),leftSymbol)
                    ||!rightFallback.Expression.IsKind(SyntaxKind.NullLiteralExpression)){return null;}
                body=select;
            }
            if(this.Symbol(body) is not IMethodSymbol{IsStatic:true,Name:"Select"} selection||selection.ContainingType.ToDisplayString()!="System.Linq.Enumerable"
                ||body.ArgumentList.Arguments is not [{Expression:InvocationExpressionSyntax nodes},{Expression:LambdaExpressionSyntax projection}]
                ||this.Symbol(nodes) is not IMethodSymbol{IsStatic:true,Name:"Nodes"} function
                ||function.ContainingType.ToDisplayString()!="Seamless.Database.SqlServer.Functions.XmlFunctions"
                ||nodes.ArgumentList.Arguments is not [var document,var xquery]
                ||Parameters(projection) is not [var right]||Unwrap(projection.ExpressionBody) is not TupleExpressionSyntax{Arguments:[var input,var node]}
                ||!SymbolEqualityComparer.Default.Equals(this.Symbol(input.Expression),leftSymbol)
                ||node.Expression is not BaseObjectCreationExpressionSyntax{Initializer:null,ArgumentList.Arguments:[var item]}
                ||this.Symbol(node.Expression) is not IMethodSymbol constructor
                ||constructor.ContainingType.OriginalDefinition.ToDisplayString()!="System.ValueTuple<T1>"
                ||!SymbolEqualityComparer.Default.Equals(this.Symbol(item.Expression),this.Model(right).GetDeclaredSymbol(right,cancellationToken))
                ||!this.TryColumnPath(XmlDocumentColumn(document.Expression),out var column,out var row)||!SymbolEqualityComparer.Default.Equals(row,leftSymbol)
                ||this.Model(xquery.Expression).GetConstantValue(xquery.Expression,cancellationToken).Value is not string query){return null;}
            return new(column,query,outer);

            ExpressionSyntax XmlDocumentColumn(ExpressionSyntax expression){
                var source=Unwrap(expression)!;
                if(source is InvocationExpressionSyntax{ArgumentList.Arguments:[var argument]} call
                    &&this.Symbol(call) is IMethodSymbol{IsStatic:true,Name:"ToText"} conversion
                    &&conversion.ContainingType.ToDisplayString()=="Seamless.Database.SqlXmlValue"){
                    return Unwrap(argument.Expression)!;
                }
                return source;
            }

            static ExpressionSyntax? Unwrap(ExpressionSyntax? expression)=>expression switch{
                CastExpressionSyntax cast=>Unwrap(cast.Expression),
                ParenthesizedExpressionSyntax parentheses=>Unwrap(parentheses.Expression),
                _=>expression
            };
        }

        private ExpressionSyntax UnwrapNullableSource(ExpressionSyntax expression){
            if(this.RowOperation(expression,"Select") is var (rows,lambda)
                &&lambda.ExpressionBody is CastExpressionSyntax cast&&Parameters(lambda) is [var parameter]
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(cast.Expression),this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken))
                &&this.Model(cast.Type).GetTypeInfo(cast.Type).Type is{} type
                &&SymbolEqualityComparer.Default.Equals(UnwrapNullable(type),this.Model(cast.Expression).GetTypeInfo(cast.Expression).Type)){
                return rows;
            }
            return expression;
        }

        private ImmutableArray<NativeExpression> JoinKeys(ExpressionSyntax expression,bool unwrapRow=false){
            if(expression is not LambdaExpressionSyntax{ExpressionBody:{} body} lambda){
                throw new Unsupported("NATIVE_JOIN","結合キーに式を指定してください。",expression);
            }
            var previous=this.nullableJoinRow;
            if(unwrapRow&&Parameters(lambda) is [var parameter]){
                this.nullableJoinRow=this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken) as IParameterSymbol;
            }
            try{
                if(body is InvocationExpressionSyntax call&&this.Symbol(call) is IMethodSymbol method
                    &&method.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SqlJoinKey"&&method.Name=="Of"){
                    return call.ArgumentList.Arguments.Select(a=>this.GroupKey(a.Expression)).ToImmutableArray();
                }
                return [this.GroupKey(body)];
            }finally{this.nullableJoinRow=previous;}
        }

        private NativeExpression GroupKey(ExpressionSyntax expression){
            if(expression is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access,ArgumentList.Arguments:[var argument]} call
                &&this.Symbol(call) is IMethodSymbol method&&method.Name=="GroupKey"
                &&method.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SqlCollation"){
                var column=SqlColumnDeclarations.Read(this.Symbol(argument.Expression),compilation);
                if(access.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var collation]} get
                    &&this.Symbol(get) is IMethodSymbol lookup&&lookup.Name=="Get"&&SymbolEqualityComparer.Default.Equals(lookup.ContainingType,method.ContainingType)
                    &&this.Model(collation.Expression).GetConstantValue(collation.Expression,cancellationToken).Value is string name){
                    var value=this.Expression(argument.Expression);
                    if(column?.Collation==name||UsesOnlyColumnCollation(argument.Expression,name)){return value;}
                    return new NativeSqlOperator("GroupCollation",[value,new NativeConstantExpression(name)]);
                }
                throw new Unsupported("NATIVE_GROUP","列の照合順序と文字列キーの照合順序を照合できません。",expression);
            }
            return this.Expression(expression);

            bool UsesOnlyColumnCollation(ExpressionSyntax input,string name){
                var textMembers=input.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
                    .Select(member=>this.Symbol(member)).OfType<IPropertySymbol>()
                    .Where(static property=>property.Type.SpecialType==SpecialType.System_String).ToArray();
                return textMembers.Length!=0&&textMembers.All(property=>SqlColumnDeclarations.Read(property,compilation)?.Collation==name);
            }
        }

        internal SqlServer.SqlServerTemporalChangeProgram? ReadTemporalChanges(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{
                Name:"RestoreTemporalChanges",ContainingType:{} owner}||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            try{
                if(executeAsOwner&&assignment is null&&parameters is [{SqlServerType:"datetime2(7)"},{SqlServerType:"datetime2(7)"}]&&
                    call.ArgumentList.Arguments is [var payload,var last,var next]&&
                    this.Model(payload.Expression).GetConstantValue(payload.Expression,cancellationToken).Value is string document&&
                    global::System.Text.Json.JsonSerializer.Deserialize<SqlServer.SqlServerTemporalChangeProgram>(document) is{} program&&
                    parameters[0].SqlServerName==program.LastCutoff&&parameters[1].SqlServerName==program.NewCutoff&&
                    SymbolEqualityComparer.Default.Equals(this.Symbol(last.Expression),method.Parameters[1])&&
                    SymbolEqualityComparer.Default.Equals(this.Symbol(next.Expression),method.Parameters[2])){
                    return program;
                }
            }catch(global::System.Text.Json.JsonException){
                // 対象手続きの宣言位置でエラーにする。
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","履歴取得の定義と所有者実行・日時引数が一致しません。",body);
        }

        internal SqlServer.SqlServerSequenceMaintenance? ReadSequenceMaintenance(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{
                Name:"RestoreSequenceMaintenance",ContainingType:{} owner}||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            try{
                var arguments=call.ArgumentList.Arguments;
                if(!executeAsOwner&&assignment is null&&arguments.Count==parameters.Length+1&&
                    this.Model(arguments[0].Expression).GetConstantValue(arguments[0].Expression,cancellationToken).Value is string document&&
                    global::System.Text.Json.JsonSerializer.Deserialize<SqlServer.SqlServerSequenceMaintenance>(document) is{} program&&
                    (program.Calls is null?parameters.Select(static parameter=>parameter.SqlServerName)
                        .SequenceEqual(["@SequenceName","@SchemaName","@TableName","@ColumnName"])&&
                        parameters.All(static parameter=>parameter.SqlServerType=="sysname"&&parameter.DefaultValue is null):parameters.IsEmpty)&&
                    arguments.Skip(1).Select(argument=>this.Symbol(argument.Expression))
                        .SequenceEqual(method.Parameters.Skip(1),SymbolEqualityComparer.Default)){
                    return program;
                }
            }catch(global::System.Text.Json.JsonException){
                // 対象手続きの宣言位置を示す。
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","採番補正の定義と引数が一致しません。",body);
        }

        internal SqlServer.SqlServerLineageAllocation? ReadLineageAllocation(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreLineageAllocation",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            if(executeAsOwner&&assignment is null&&parameters is [
                {SqlServerName:"@TableName",SqlServerType:"sysname",ClrType:"System.String",DefaultValue:null},
                {SqlServerName:"@NewCutoffTime",SqlServerType:"datetime2(7)",ClrType:"System.DateTime",DefaultValue:null}]
                &&call.ArgumentList.Arguments is [var table,var result,var tableName,var cutoff]
                &&call.ArgumentList.Arguments.All(static argument=>argument.NameColon is null)
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(tableName.Expression),method.Parameters[1])
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(cutoff.Expression),method.Parameters[2])
                &&this.RestoreIdentifier(table.Expression) is{} target&&this.RestoreIdentifier(result.Expression) is{} column){
                return new(target,column);
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","取り込み履歴の開始定義と引数が一致しません。",body);
        }

        private string? RestoreIdentifier(ExpressionSyntax expression)=>
            this.Model(expression).GetConstantValue(expression,cancellationToken).Value is string{Length:>0 and <=128} name?name:null;

        internal SqlServer.SqlServerPolicyRemoval? ReadPolicyRemoval(ExpressionSyntax body,ImmutableArray<NativeParameter> parameters,
            bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestorePolicyRemoval",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            if(executeAsOwner&&assignment is null&&parameters.IsEmpty&&call.ArgumentList.Arguments is [
                {NameColon:null,Expression:TupleExpressionSyntax{Arguments:[var policySchema,var policyName]}},
                {NameColon:null,Expression:TupleExpressionSyntax{Arguments:[var functionSchema,var functionName]}}]
                &&this.RestoreIdentifier(policySchema.Expression) is{} schema&&this.RestoreIdentifier(policyName.Expression) is{} policy
                &&this.RestoreIdentifier(functionSchema.Expression) is{} routineSchema&&this.RestoreIdentifier(functionName.Expression) is{} function){
                return new(schema,policy,routineSchema,function);
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","削除するポリシーと関数のスキーマ名、名前を指定してください。",body);
        }

        internal SqlServer.SqlServerSimulationCleanup? ReadSimulationCleanup(ExpressionSyntax body,ImmutableArray<NativeParameter> parameters,
            bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreSimulationCleanup",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            if(executeAsOwner&&assignment is null&&parameters.IsEmpty&&call.ArgumentList.Arguments is [
                {NameColon:null,Expression:CollectionExpressionSyntax{Elements.Count:>0} procedures},
                {NameColon:null,Expression:var function}]&&this.RestoreIdentifier(function) is{} functionName){
                var names=new List<string>(procedures.Elements.Count);
                foreach(var element in procedures.Elements){
                    if(element is not ExpressionElementSyntax{Expression:var target}||this.RestoreIdentifier(target) is not{} name){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","削除する手続き名を指定してください。",element);
                    }
                    names.Add(name);
                }
                return new(names.ToArray(),functionName);
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","削除する手続きの一覧と関数名を指定してください。",body);
        }

        internal SqlServer.SqlServerTransactionalProcedure? ReadTransactionalProcedure(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreTransactionalProcedure",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            try{
                if(assignment is null&&call.ArgumentList.Arguments.Count==parameters.Length+1&&
                    call.ArgumentList.Arguments.All(static argument=>argument.NameColon is null)&&
                    call.ArgumentList.Arguments.Skip(1).Select(argument=>this.Symbol(argument.Expression))
                        .SequenceEqual(method.Parameters.Skip(1),SymbolEqualityComparer.Default)&&
                    this.Model(call.ArgumentList.Arguments[0].Expression).GetConstantValue(call.ArgumentList.Arguments[0].Expression).Value is string document&&
                    global::System.Text.Json.JsonSerializer.Deserialize<SqlServer.SqlServerTransactionalProcedure>(document) is{} program&&
                    program.ExecuteAsOwner==executeAsOwner){return program;}
            }catch(global::System.Text.Json.JsonException){
                // 対象手続きの宣言位置を示す。
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","取引手続きの構文・引数・実行主体が一致しません。",body);
        }

        internal SqlServer.SqlServerRoleMaintenance? ReadRoleMaintenance(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreRoleMaintenance",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            var arguments=call.ArgumentList.Arguments;
            if(executeAsOwner&&assignment is null&&arguments.Count==parameters.Length+1&&
                arguments.All(static argument=>argument.NameColon is null)&&
                this.Model(arguments[0].Expression).GetConstantValue(arguments[0].Expression,cancellationToken).Value is bool addMember&&
                parameters.All(static parameter=>parameter is {SqlServerType:"sysname",ClrType:"System.String",DefaultValue:null})&&
                parameters.Select(static parameter=>parameter.SqlServerName).SequenceEqual(addMember?["@RoleName","@UserName"]:["@RoleName"])&&
                arguments.Skip(1).Select(argument=>this.Symbol(argument.Expression)).SequenceEqual(method.Parameters.Skip(1),SymbolEqualityComparer.Default)){
                return addMember?SqlServer.SqlServerRoleMaintenance.AddMemberIfMissing:SqlServer.SqlServerRoleMaintenance.CreateRoleIfMissing;
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","ロール操作の実行主体または引数を復元できません。",body);
        }

        internal SqlServer.SqlServerStockLevel? ReadStockLevel(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreStockLevel",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            if(!executeAsOwner&&assignment is null&&parameters is [{SqlServerName:"@st_w_id"},{SqlServerName:"@st_d_id"},{SqlServerName:"@threshold"}]
                &&parameters.All(static item=>item is {SqlServerType:"int",ClrType:"System.Int32",DefaultValue:null})
                &&call.ArgumentList.Arguments is [var history,_,_,_]
                &&call.ArgumentList.Arguments.All(static argument=>argument.NameColon is null)
                &&call.ArgumentList.Arguments.Skip(1).Select(argument=>this.Symbol(argument.Expression))
                    .SequenceEqual(method.Parameters.Skip(1),SymbolEqualityComparer.Default)
                &&this.Model(history.Expression).GetConstantValue(history.Expression,cancellationToken).Value is int length&&length>0){
                return new(length);
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","TPC_C の在庫照会定義と引数が一致しません。",body);
        }

        internal SqlServer.SqlServerProcedureSequence? ReadProcedureSequence(ExpressionSyntax body,ImmutableArray<NativeParameter> parameters,
            bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreProcedureSequence",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            var arguments=call.ArgumentList.Arguments;
            if(executeAsOwner||assignment is not null||!parameters.IsEmpty
                ||arguments.Count is <1 or >2
                ||arguments[0] is not{NameColon:null,Expression:CollectionExpressionSyntax{Elements.Count:>0} collection}){
                throw new Unsupported("NATIVE_SQL_PROCEDURE","手続き呼び出しの一覧が必要です。",body);
            }
            var asDbo=false;
            if(arguments.Count==2){
                if(arguments[1] is not{Expression:var principal}
                    ||arguments[1].NameColon is{} name&&name.Name.Identifier.ValueText!="executeStatisticsAsDbo"
                    ||this.Model(principal).GetConstantValue(principal,cancellationToken).Value is not bool enabled){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","統計の更新を dbo として実行するか指定してください。",body);
                }
                asDbo=enabled;
            }
            var calls=new List<SqlServer.SqlServerProcedureSequence.Call>(collection.Elements.Count);
            foreach(var entry in collection.Elements){
                if(entry is not ExpressionElementSyntax{Expression:TupleExpressionSyntax{Arguments:[var schema,var procedure]}}
                    ||this.Model(schema.Expression).GetConstantValue(schema.Expression,cancellationToken).Value is not string{Length:>0 and <=128} schemaName
                    ||this.Model(procedure.Expression).GetConstantValue(procedure.Expression,cancellationToken).Value is not string{Length:>0 and <=128} procedureName){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","呼び出し先のスキーマ名と手続き名が必要です。",entry);
                }
                calls.Add(new(schemaName,procedureName));
            }
            return new(calls.ToArray(),asDbo);
        }

        internal SqlServer.SqlServerLargeSalePopulation? ReadLargeSalePopulation(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreLargeSalePopulation",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            try{
                if(executeAsOwner&&assignment is null&&parameters is [{SqlServerName:"@EstimatedRowsFor2012",SqlServerType:"bigint",
                        ClrType:"System.Int64",DefaultValue:NativeConstantExpression{Value:long}}]
                    &&call.ArgumentList.Arguments is [{NameColon:null,Expression:var definition},{NameColon:null,Expression:var rows}]
                    &&SymbolEqualityComparer.Default.Equals(this.Symbol(rows),method.Parameters[1])
                    &&this.Model(definition).GetConstantValue(definition,cancellationToken).Value is string document
                    &&global::System.Text.Json.JsonSerializer.Deserialize<SqlServer.SqlServerLargeSalePopulation>(document) is{} program){return program;}
            }catch(global::System.Text.Json.JsonException){
                // 対象手続きの宣言位置を示す。
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","大規模売上表の投入定義と件数の引数が一致しません。",body);
        }

        internal T? ReadUnparameterizedProgram<T>(ExpressionSyntax body,ImmutableArray<NativeParameter> parameters,
            bool matchesExecutionContext,NativeConditionalAssignment? assignment,string restoreMethod) where T:class {
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:var name,ContainingType:{} owner}
                ||name!=restoreMethod||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            try{
                if(matchesExecutionContext&&assignment is null&&parameters.IsEmpty&&call.ArgumentList.Arguments is [{NameColon:null,Expression:var definition}]
                    &&this.Model(definition).GetConstantValue(definition,cancellationToken).Value is string document
                    &&global::System.Text.Json.JsonSerializer.Deserialize<T>(document) is{} program){return program;}
            }catch(global::System.Text.Json.JsonException){
                // 対象手続きの宣言位置を示す。
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE",$"{restoreMethod} の SQL Server 実行主体または引数が一致しません。",body);
        }

        internal SqlServer.SqlServerDateDimensionPopulation? ReadDateDimensionPopulation(ExpressionSyntax body,IMethodSymbol method,
            ImmutableArray<NativeParameter> parameters,bool executeAsOwner,NativeConditionalAssignment? assignment){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreDateDimensionPopulation",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            try{
                if(executeAsOwner&&assignment is null&&parameters is [{SqlServerName:"@YearNumber",SqlServerType:"int",ClrType:"System.Int32",DefaultValue:null}]
                    &&call.ArgumentList.Arguments is [var definition,var year]&&definition.NameColon is null&&year.NameColon is null
                    &&SymbolEqualityComparer.Default.Equals(this.Symbol(year.Expression),method.Parameters[1])
                    &&this.Model(definition.Expression).GetConstantValue(definition.Expression,cancellationToken).Value is string document
                    &&global::System.Text.Json.JsonSerializer.Deserialize<SqlServer.SqlServerDateDimensionPopulation>(document) is{} program){return program;}
            }catch(global::System.Text.Json.JsonException){
                // 対象手続きの宣言位置を示す。
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","日付ディメンションの投入定義と年の引数が一致しません。",body);
        }

        public (ExpressionSyntax Query,NativeEmptyResultCheck? Check) UnwrapEmptyResultCheck(ExpressionSyntax body,bool executeAsOwner){
            if(body is not InvocationExpressionSyntax call||this.Symbol(call) is not IMethodSymbol{Name:"RestoreEmptyResultCheck",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return (body,null);}
            if(executeAsOwner&&call.ArgumentList.Arguments is [var query,var notice,var number,var message,var state]
                &&call.ArgumentList.Arguments.All(static argument=>argument.NameColon is null)
                &&Constant(notice) is string print&&Constant(number) is int errorNumber&&errorNumber>=50000
                &&Constant(message) is string errorMessage&&Constant(state) is int errorState&&errorState is >=0 and <=255){
                return (query.Expression,new(print,errorNumber,errorMessage,errorState));
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","0行時の通知とエラーには SQL Server 所有者実行と定数を指定してください。",body);
            object? Constant(ArgumentSyntax argument)=>this.Model(argument.Expression).GetConstantValue(argument.Expression,cancellationToken).Value;
        }

        internal ExpressionSyntax UnwrapRowCountNotification(ExpressionSyntax body,out bool suppress){
            if(body is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax member,ArgumentList.Arguments:[]} call
                &&this.Symbol(call) is IMethodSymbol{Name:"WithoutRowCountNotification",IsStatic:false,ContainingType:var owner}&&IsResultSet(owner)){
                suppress=true;
                return member.Expression;
            }
            suppress=false;
            return body;
        }

        /// <summary>行の型を持つ結果セットか。</summary>
        private static bool IsResultSet(ITypeSymbol? type)=>type is INamedTypeSymbol{Name:"ResultSet",Arity:1} result&&result.ContainingNamespace.ToDisplayString()=="Seamless.Database";
        private bool IsResultSet(ExpressionSyntax value)=>IsResultSet(this.Model(value).GetTypeInfo(value,cancellationToken).Type);
        /// <summary>ResultSet.Of([列…],行) の列と行。その形でなければ null。</summary>
        private (CollectionExpressionSyntax Columns,ExpressionSyntax Rows)? ResultParts(ExpressionSyntax value)=>
            value is InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:CollectionExpressionSyntax columns},var rows]} call
                &&this.Symbol(call) is IMethodSymbol{IsStatic:true,Name:"Of"} method&&method.ContainingType.ToDisplayString()=="Seamless.Database.ResultSet"?(columns,rows.Expression):null;
        /// <summary>手続きの1行の中の値。値の組ならその中の値、そうでなければその値1つ。</summary>
        private static IReadOnlyList<ExpressionSyntax> RowValues(ExpressionSyntax row){
            while(row is ParenthesizedExpressionSyntax parenthesized){row=parenthesized.Expression;}
            if(row is TupleExpressionSyntax tuple){return [..tuple.Arguments.Select(static argument=>argument.Expression)];}
            return row is DefaultExpressionSyntax?[]:[row];
        }
        /// <summary>並べ替えの後で結果に残す、先頭の列の数。row=>(row.Item1,row.Item2) の形だけを読む。</summary>
        private static int ShownColumns(ExpressionSyntax shown){
            if(shown is LambdaExpressionSyntax{ExpressionBody:{} row} lambda&&Parameters(lambda) is [var parameter]){
                var values=RowValues(row);
                if(values.Count>0&&values.Select((value,index)=>(value,index)).All(item=>item.value is MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax source,Name.Identifier.ValueText:var member}
                    &&source.Identifier.ValueText==parameter.Identifier.ValueText&&member==FormattableString.Invariant($"Item{item.index+1}"))){return values.Count;}
            }
            throw new Unsupported("NATIVE_SQL_PROCEDURE","並べ替えの後に残す列は、先頭から順に、row=>(row.Item1,row.Item2) の形で書いてください。",shown);
        }

        public (NativeQuery Query,int? RowCount) ProcedureQuery(ExpressionSyntax body){
            if(body is BaseObjectCreationExpressionSyntax{Initializer:null,ArgumentList.Arguments:[var rows]}&&this.IsResultSet(body)){
                return (this.Query(rows.Expression),null);
            }
            var order=new List<(int Index,bool Descending)>();
            int? rowCount=null;
            int? top=null;
            int? visibleColumns=null;
            if(body is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax member,ArgumentList.Arguments:[var limit]} rowLimit
                &&ResultOperation(rowLimit,"WithSqlRowCount")&&this.Model(limit.Expression).GetConstantValue(limit.Expression,cancellationToken).Value is int count&&count>=0){
                rowCount=count;
                body=member.Expression;
            }
            if(body is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax topMember,ArgumentList.Arguments:[var topLimit]} take
                &&ResultOperation(take,"WithSqlTop")&&this.Model(topLimit.Expression).GetConstantValue(topLimit.Expression,cancellationToken).Value is int topCount&&topCount>=0){
                top=topCount;
                body=topMember.Expression;
            }
            if(body is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax orderMember} sort&&ResultOperation(sort,"WithSqlOrder")){
                var arguments=sort.ArgumentList.Arguments;
                if(this.Symbol(sort) is IMethodSymbol{Parameters.Length:2}){visibleColumns=ShownColumns(arguments[0].Expression);}
                foreach(var argument in arguments.Skip(visibleColumns.HasValue?1:0)){
                    if(argument.Expression is not TupleExpressionSyntax{Arguments:[var index,var descending]}
                        ||this.Model(index.Expression).GetConstantValue(index.Expression,cancellationToken).Value is not int ordinal
                        ||this.Model(descending.Expression).GetConstantValue(descending.Expression,cancellationToken).Value is not bool direction){
                        throw new Unsupported("NATIVE_SQL_PROCEDURE","結果の順序には定数の列番号と方向を指定してください。",argument);
                    }
                    order.Add((ordinal,direction));
                }
                body=orderMember.Expression;
            }
            if(this.ResultParts(body) is not var (columns,source)){
                throw new Unsupported("NATIVE_SQL_PROCEDURE","結果の列定義と行の射影を読み取れません。ResultSet.Of([列…],行) の形で書いてください。",body);
            }
            var (query,projections)=ReadRows(source);
            if(visibleColumns>projections.Length){
                throw new Unsupported("NATIVE_SQL_PROCEDURE","結果列の数が射影の列数を超えています。",body);
            }
            var stages=query.Stages;
            for(var index=0;index<order.Count;index++){
                var key=order[index];
                if(key.Index<0||key.Index>=projections.Length){throw new Unsupported("NATIVE_SQL_PROCEDURE","並び順の列番号が結果列の範囲外です。",body);}
                stages=stages.Add(new NativeOrder(new(new NativeColumnExpression(projections[key.Index].Name),key.Descending),index!=0));
            }
            if(top.HasValue){stages=stages.Add(new NativeTake(top.Value));}
            return (query with{Stages=stages,VisibleResultColumns=visibleColumns},rowCount);

            (NativeQuery Query,ImmutableArray<NativeProjection> Projection) ReadRows(ExpressionSyntax rows){
                if(this.EnumerableCall(rows) is{Name:"AsEnumerable",Arguments:[var ordered]}){return ReadRows(ordered);}
                if(rows is not InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax select} call
                    ||this.Symbol(call) is not IMethodSymbol method){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","結果の行の射影を読み取れません。",rows);
                }
                var owner=(method.ReducedFrom??method).ContainingType.ToDisplayString();
                if(this.RecursiveRows(call,method,ReadRows) is{} recursive){
                    return (recursive.Rows.Query with{RecursiveCte=recursive.Definition},recursive.Rows.Projection);
                }
                if(owner=="System.Linq.Enumerable"&&method.Name=="Concat"&&method.ReducedFrom is null
                    &&call.ArgumentList.Arguments is [var first,var second]){
                    var (left,output)=ReadRows(first.Expression);
                    var (right,_)=ReadRows(second.Expression);
                    return (left with{Stages=left.Stages.Add(new NativeSetOperation(right,"Concat"))},output);
                }
                if(method.Name!="Select"||owner is not("Seamless.Linq.Set" or "System.Linq.Enumerable" or "Seamless.Linq.Enumerable")){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","結果の行の射影を読み取れません。",call);
                }
                var (projectionSource,projection)=call.ArgumentList.Arguments switch{
                    [{Expression:LambdaExpressionSyntax lambda}] when method.ReducedFrom is not null=>(select.Expression,lambda),
                    [var input,{Expression:LambdaExpressionSyntax lambda}] when method.IsStatic&&method.ReducedFrom is null=>(input.Expression,lambda),
                    _=>throw new Unsupported("NATIVE_SQL_PROCEDURE","結果の行の射影を読み取れません。",call),
                };
                var inputQuery=this.Query(projectionSource);
                var projected=this.ReadProjection(projection,Grouping(inputQuery),ReadResultColumns);
                return (NativeExpressionMap.SelectGroups(inputQuery,projected),projected);
            }

            ImmutableArray<NativeProjection> ReadResultColumns(ExpressionSyntax value){
                var values=RowValues(value);
                if(columns.Elements.Count!=values.Count){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","結果列と返される値の個数が一致しません。",value);
                }
            var projections=ImmutableArray.CreateBuilder<NativeProjection>();
            for(var index=0;index<columns.Elements.Count;index++){
                if(columns.Elements[index] is not ExpressionElementSyntax{Expression:InvocationExpressionSyntax column}
                    ||this.Symbol(column) is not IMethodSymbol factory||factory.Name!="FromSql"||factory.ContainingType.ToDisplayString()!="Seamless.Database.ResultColumn"
                    ||this.Model(column.ArgumentList.Arguments[0].Expression).GetConstantValue(column.ArgumentList.Arguments[0].Expression,cancellationToken).Value is not string name){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","結果列の名前を確定できません。",columns.Elements[index]);
                }
                var sqlType=this.Model(column.ArgumentList.Arguments[2].Expression).GetConstantValue(column.ArgumentList.Arguments[2].Expression,cancellationToken).Value as string;
                var length=this.Model(column.ArgumentList.Arguments[3].Expression).GetConstantValue(column.ArgumentList.Arguments[3].Expression,cancellationToken).Value as int?;
                projections.Add(new(name,ResultType(this.Expression(values[index]),sqlType,length)));
            }
                return projections.ToImmutable();
            }

            bool ResultOperation(InvocationExpressionSyntax invocation,string name)=>
                this.Symbol(invocation) is IMethodSymbol method&&method.Name==name&&IsResultSet(method.ContainingType);
        }

        private NativeExpression Lambda(ExpressionSyntax expression){
            if(expression is not LambdaExpressionSyntax lambda||lambda.Body is not ExpressionSyntax body){throw new Unsupported("NATIVE_UNSUPPORTED_LAMBDA","Expected an expression lambda.",expression);}
            if(lambda is ParenthesizedLambdaExpressionSyntax p&&p.ParameterList.Parameters.Count!=1){throw new Unsupported("NATIVE_UNSUPPORTED_LAMBDA","Indexed lambdas are unsupported.",lambda);}
            return this.WithRow(lambda,()=>this.Expression(body));
        }

        private T WithRow<T>(LambdaExpressionSyntax lambda,Func<T> read){
            var previous=this.activeRow;
            this.activeRow=Parameters(lambda) is [var parameter]?this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken):null;
            try{return read();}finally{this.activeRow=previous;}
        }

        // 重なった行が残りうる射影・連結・結合(IEnumerable の Select・Concat・Join)。
        private readonly HashSet<NativeQueryStage> repeatedRows=new(ReferenceEqualityComparer.Instance);
        private bool MayRepeat(NativeQuery query)=>
            query.Stages.LastOrDefault(static stage=>stage is not(NativeFilter or NativeOrder or NativeTake or NativeLimit)) is{} last&&this.repeatedRows.Contains(last);

        // 同じ行が2つ出ないと証明できる問い合わせか。証明できるのは、1行だけのもの、DISTINCT・UNION・INTERSECT・EXCEPT の後、
        // GROUP BY のキーを全部返す射影、主キーの列を全部返す1つの表の射影。
        private static bool HasUniqueRows(NativeQuery query){
            // 値が決まれば行が1つに決まる列。証明できない間は null。
            string[]? key=query.Singleton.HasValue?[]:query is{SystemTimeAsOf:null,Table.PrimaryKey:{Length:>0} primary}?[..primary]:null;
            var all=query.Table?.Columns.Select(static column=>column.Name).ToArray();
            NativeGroup? group=null;
            foreach(var stage in query.Stages){
                switch(stage){
                    case NativeFilter or NativeOrder or NativeTake or NativeLimit:break;
                    // 和集合では、左右の行が同じ主キーを持ちうるので、列を全部そろえて初めて1つに決まる。
                    case NativeSetOperation{Operator:"Union"}:key=all;break;
                    case NativeDistinct or NativeSetOperation{Operator:"Intersect" or "Except"}:key??=all;break;
                    case NativeGroup grouping:(key,all,group)=(null,null,grouping);break;
                    case NativeSelect select:
                        var names=group is null?key?.Select(name=>Returned(select,new NativeColumnExpression(name)))
                            :group.Rollup?null:group.Keys.Select(value=>Returned(select,value is NativeSqlOperator{Operator:"GroupCollation",Operands:[var operand,_]}?operand:value));
                        key=names?.ToArray() is{} returned&&!returned.Contains(null)?returned.OfType<string>().ToArray():null;
                        all=select.Columns.Select(static column=>column.Name).ToArray();
                        group=null;
                        break;
                    case NativeAggregate:(key,all)=([],["Value"]);break;
                    default:(key,all)=(null,null);break;
                }
            }
            return key is not null;

            static string? Returned(NativeSelect select,NativeExpression value)=>select.Columns.FirstOrDefault(column=>column.Expression==value)?.Name;
        }

        // 集合演算の枝。ORDER BY で終わる枝と、かっこが無いと計算の順番が変わる右の枝は、列をそのまま返す射影を重ねて派生表にする。
        private static NativeQuery SetBranch(NativeQuery query,string operation,bool right,SyntaxNode source){
            while(true){
                // 重なりを除く集合演算の枝では、最後の DISTINCT は書き出されない。
                var stages=operation!="Concat"&&query.Stages.LastOrDefault() is NativeDistinct?query.Stages[..^1]:query.Stages;
                var ordered=(stages.LastOrDefault() is NativeSelect?stages[..^1]:stages).LastOrDefault() is NativeLimit{Order.IsEmpty:false};
                if(!ordered&&!(right&&stages.LastOrDefault() is NativeSetOperation inner&&(operation=="Except"||inner.Operator!=operation))){return query;}
                var names=query.Stages.LastOrDefault(static stage=>stage is NativeSelect or NativeJoin or NativeXmlApply or NativeGroup or NativeAggregate) switch{
                    NativeSelect select=>select.Columns.Select(static column=>column.Name),
                    null when query.Table is{} table=>table.Columns.Select(static column=>column.Name),
                    _=>throw new Unsupported("NATIVE_UNSUPPORTED_QUERY","集合演算の枝が返す列を解決できません。",source)
                };
                query=query with{Stages=query.Stages.Add(new NativeSelect([..names.Select(static name=>new NativeProjection(name,new NativeColumnExpression(name)))]))};
            }
        }

        // 重なった行を除く。SQL が等しいかどうかを比べられない列があるときは断る。
        private NativeDistinct Distinct(ITypeSymbol row,SyntaxNode source){
            var column=row is INamedTypeSymbol{IsTupleType:true} tuple?tuple.TupleElements.FirstOrDefault(element=>Incomparable(element,element.Type))
                :row.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(property=>Incomparable(property,property.Type)) as ISymbol;
            if(column is null){return new();}
            throw new Unsupported("NATIVE_UNSUPPORTED_QUERY","列 "+column.Name+" は SQL で等しいかどうかを比べられない型なので、重なった行を除けません。"
                +"重なりを残すなら、IEnumerable<行> を返して Enumerable.Select で書いてください。",source);

            bool Incomparable(ISymbol member,ITypeSymbol type)=>UnwrapNullable(type).ToDisplayString()
                    is "Seamless.Database.SqlXmlValue" or "Microsoft.SqlServer.Types.SqlGeography" or "Microsoft.SqlServer.Types.SqlGeometry"
                ||SqlColumnDeclarations.Read(member,compilation)?.SqlTypeName is "xml" or "text" or "ntext" or "image" or "geography" or "geometry";
        }

        private ImmutableArray<NativeProjection>Project(ExpressionSyntax expression,NativeGroup? grouped)=>expression is LambdaExpressionSyntax lambda
            ?this.ReadProjection(lambda,grouped,this.ProjectionColumns):throw new Unsupported("NATIVE_UNSUPPORTED_PROJECTION","Expected a projection lambda.",expression);

        // 行が値1つだけの問い合わせか。FROM の無い値と、列を1つだけ選んだ結果がそうで、行の変数はその列 Value を表す。
        private static bool IsSingleValue(NativeQuery query)=>
            query.Stages.LastOrDefault(static stage=>stage is NativeSelect or NativeAggregate or NativeJoin or NativeGroup or NativeSetOperation) switch{
                null=>query.Singleton.HasValue,
                NativeSelect{Columns:[{Name:"Value"}]}=>true,
                _=>false
            };
        // GROUP BY の組を読む問い合わせなら、そのまとめ方。HAVING の後も、読むのは組のまま。
        private static NativeGroup? Grouping(NativeQuery query){
            var end=query.Stages.Length;
            while(end>0&&query.Stages[end-1] is NativeFilter){end--;}
            return end>0?query.Stages[end-1] as NativeGroup:null;
        }
        private T ReadProjection<T>(LambdaExpressionSyntax lambda,NativeGroup? grouped,Func<ExpressionSyntax,T> reader){
            if(lambda.ExpressionBody is{} expression){return this.WithRow(lambda,()=>reader(expression));}
            if(grouped is not null&&Parameters(lambda) is [var input]&&this.Model(input).GetDeclaredSymbol(input,cancellationToken) is{} group
                &&lambda.Block?.Statements is [LocalDeclarationStatementSyntax{
                    Declaration.Variables:[{Initializer.Value:InvocationExpressionSyntax first} local]},ReturnStatementSyntax{Expression:{} body}]
                &&this.Symbol(first) is IMethodSymbol{IsStatic:true} method&&method.Name==(grouped.Rollup?"FirstOrDefault":"First")
                &&method.ContainingType.ToDisplayString()=="System.Linq.Enumerable"
                &&first.ArgumentList.Arguments is [var argument]&&SymbolEqualityComparer.Default.Equals(group,this.Symbol(argument.Expression))
                &&this.Model(local).GetDeclaredSymbol(local,cancellationToken) is{} row){
                this.groupRows.Add(group,row);
                if(grouped.Rollup){this.rollupGroups.Add(group,grouped);}
                var enclosing=this.activeRow;
                this.activeRow=row;
                try{return reader(body);}finally{
                    this.activeRow=enclosing;
                    this.groupRows.Remove(group);
                    this.rollupGroups.Remove(group);
                }
            }
            throw new Unsupported("NATIVE_UNSUPPORTED_PROJECTION","射影の本体を SQL へ変換できません。",lambda);
        }

        private ImmutableArray<NativeProjection> ProjectionColumns(ExpressionSyntax body){
            while(body is ParenthesizedExpressionSyntax parentheses){body=parentheses.Expression;}
            if(body is CastExpressionSyntax {Expression:TupleExpressionSyntax candidate} cast
                &&this.Model(cast.Type).GetTypeInfo(cast.Type,cancellationToken).Type is INamedTypeSymbol{IsTupleType:true} target
                &&this.Model(candidate).GetTypeInfo(candidate,cancellationToken).Type is INamedTypeSymbol{IsTupleType:true} source
                &&source.TupleElements.Select(static element=>element.Type).SequenceEqual(target.TupleElements.Select(static element=>element.Type),SymbolEqualityComparer.Default)){
                body=candidate;
            }
            if(body is TupleExpressionSyntax tuple){
                return tuple.Arguments.Select((argument,index)=>new NativeProjection(
                    "Item"+(index+1).ToString(global::System.Globalization.CultureInfo.InvariantCulture),this.Expression(argument.Expression))).ToImmutableArray();
            }
            if(body is AnonymousObjectCreationExpressionSyntax anonymous){return anonymous.Initializers.Select(i=>new NativeProjection(i.NameEquals?.Name.Identifier.ValueText??(i.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText??throw new Unsupported("NATIVE_UNSUPPORTED_PROJECTION","Projection name is missing.",i),this.Expression(i.Expression))).ToImmutableArray();}
            if(body is BaseObjectCreationExpressionSyntax creation&&this.Symbol(creation) is IMethodSymbol constructor){
                if(creation.Initializer is not null){throw new Unsupported("NATIVE_UNSUPPORTED_PROJECTION","Object initializers are not yet supported.",creation);}
                var arguments=creation.ArgumentList?.Arguments??default;
                return arguments.Select((argument,index)=>{
                    var parameter=constructor.Parameters[index];
                    var member=constructor.ContainingType.GetMembers().OfType<IPropertySymbol>()
                        .FirstOrDefault(property=>property.Name.Equals(parameter.Name,StringComparison.OrdinalIgnoreCase));
                    var metadata=SqlColumnDeclarations.Read(member,compilation);
                    var sqlType=metadata?.SqlTypeName;
                    var sqlLength=metadata is { MaximumLength:>=0 }?metadata.MaximumLength:(int?)null;
                    var sqlPrecision=metadata is { Precision:>=0 }?metadata.Precision:(int?)null;
                    var sqlScale=metadata is { Scale:>=0 }?metadata.Scale:(int?)null;
                    var source=argument.Expression;
                    var isTableFunctionResult=SymbolEqualityComparer.Default.Equals(constructor.ContainingType,this.tableFunctionRow);
                    var requiredResult=isTableFunctionResult&&!IsNullable(parameter.Type,parameter.NullableAnnotation);
                    if(requiredResult){
                        while(source is ParenthesizedExpressionSyntax parentheses){source=parentheses.Expression;}
                        if(parameter.Type.ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit"&&source is ConditionalExpressionSyntax bit&&
                            IsBitValue(bit.WhenTrue,"One")&&IsBitValue(bit.WhenFalse,"Zero")){
                            source=bit.Condition;
                            while(source is ParenthesizedExpressionSyntax parentheses){source=parentheses.Expression;}
                        }
                        if(source is BinaryExpressionSyntax{Right:ThrowExpressionSyntax{Expression:ObjectCreationExpressionSyntax failure}} guard&&
                            guard.IsKind(SyntaxKind.CoalesceExpression)&&this.Symbol(failure) is IMethodSymbol exception&&
                            exception.ContainingType.ToDisplayString()=="Seamless.Database.Query.SqlQueryException"&&
                            failure.ArgumentList?.Arguments is [_,var error]&&this.Model(error.Expression).GetConstantValue(error.Expression,cancellationToken).Value is 515){
                            source=guard.Left;
                        }
                    }
                    if(isTableFunctionResult){
                        var declared=FunctionColumnLength(constructor.ContainingType,parameter) is{} width?FormattableString.Invariant($"nvarchar({width})"):this.tableFunctionTypes?[index];
                        source=this.WithoutLengthCheck(source,declared,parameter.Name,argument);
                    }
                    var value=ResultType(this.Expression(source),sqlType,sqlLength,sqlPrecision,sqlScale);
                    if(!isTableFunctionResult){value=this.Declared(value,source,parameter.Type,sqlType,sqlLength,sqlPrecision,sqlScale);}
                    if(requiredResult){value=PreserveNonNullResult(value);}
                    if(sqlType is "varchar" or "char"&&value is NativeConstantExpression{Value:string}
                        &&sqlLength is >0 and var length){
                        var sized=new NativeSqlConversion(sqlType+"("+length.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+")",value);
                        // CONVERT 単体では SQL Server が非 NULL の文字列リテラルも NULL 許容列と判定する。
                        value=new NativeSqlOperator("NonNullLiteral",[sized,new NativeConstantExpression("")]);
                    }
                    return new NativeProjection(member is not null?this.ColumnName(member):constructor.ContainingType.IsTupleType?"Item"+(index+1).ToString(global::System.Globalization.CultureInfo.InvariantCulture):parameter.Name,value);
                }).ToImmutableArray();
            }
            return [new("Value",this.Expression(body))];

            bool IsBitValue(ExpressionSyntax expression,string name)=>this.Symbol(expression) is{} symbol&&symbol.IsStatic&&
                symbol.Name==name&&symbol.ContainingType?.ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit";
        }

        // 結果の列の型と、式を SQL に書いたときの型が違うときは、列の型へ変える。
        private NativeExpression Declared(NativeExpression value,ExpressionSyntax source,ITypeSymbol type,string? sqlType,int? length,int? precision,int? scale){
            if(value is NativeColumnExpression or NativeConstantExpression{Value:null}){return value;}
            if(sqlType is "varchar" or "nvarchar"&&length is >0){
                value=this.Widened(value,Sized(sqlType,length.Value));
                // CONVERT だけだと、SQL Server は定数の列も NULL を許す列とみなす。
                if(value is NativeConstantExpression{Value:string literal}&&(sqlType=="varchar"||literal.Length!=length)){
                    return new NativeSqlOperator("NonNullLiteral",[new NativeSqlConversion(Sized(sqlType,length.Value),value),new NativeConstantExpression("")]);
                }
            }
            if(sqlType is "varchar" or "char"){
                // SQL の文字の定数は nvarchar なので、つないだ結果も nvarchar になる。
                return length is >0&&value is NativeSqlOperator{Operator:"Concat" or "ConcatStrings",Operands:var parts}&&parts.Any(HasText)?new NativeSqlConversion(Sized(sqlType,length.Value),value):value;
            }
            var wanted=sqlType is "decimal" or "numeric"&&precision is >0?FormattableString.Invariant($"{sqlType}({precision},{scale??0})"):IntegerName(UnwrapNullable(type).SpecialType);
            var natural=value is NativeSqlConversion conversion?conversion.Type:this.TypeOf(source) is{} known?TypeText(known):null;
            return wanted is null||natural is null||wanted==natural?value:new NativeSqlConversion(wanted,value);

            static bool HasText(NativeExpression part)=>part is NativeConstantExpression{Value:string}||part is NativeSqlOperator{Operator:"Concat" or "ConcatStrings",Operands:var inner}&&inner.Any(HasText);
        }

        private static NativeExpression ResultType(NativeExpression expression,string? sqlType,int? length,int? precision=null,int? scale=null){
            if(expression is NativeSqlOperator{Operator:"XmlValue",Operands:[_,_,NativeConstantExpression{Value:string valueType}]}&&valueType==sqlType){return expression;}
            if(sqlType is "money" or "smallmoney"&&expression is not NativeColumnExpression){return new NativeSqlConversion(sqlType,expression);}
            if(sqlType=="numeric"&&precision is >=1 and <=38&&scale is >=0&&scale<=precision&&expression is not NativeColumnExpression){
                var target=FormattableString.Invariant($"numeric({precision},{scale})");
                return expression is NativeSqlConversion{Style:null} conversion
                    &&conversion.Type==FormattableString.Invariant($"decimal({precision},{scale})")
                    ?conversion with{Type=target}:new NativeSqlConversion(target,expression);
            }
            if(expression is NativeSqlOperator{Operator:"Case"}&&sqlType is "varchar" or "char"&&length is >=1 and <=8000){
                var sized=new NativeSqlConversion(sqlType+"("+length.Value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+")",expression);
                // SQL Server は文字列の CONVERT を NULL 許容とみなす。全分岐が文字列定数なら、その推論だけを補正できる。
                return AlwaysText(expression)?new NativeSqlOperator("NonNullLiteral",[sized,new NativeConstantExpression("")]):sized;
            }
            return expression;

            static bool AlwaysText(NativeExpression value)=>value is NativeConstantExpression{Value:string}
                ||value is NativeSqlOperator{Operator:"Case",Operands:[_,var then,var otherwise]}&&AlwaysText(then)&&AlwaysText(otherwise);
        }

        private static NativeExpression PreserveNonNullResult(NativeExpression expression){
            if(expression is not NativeSqlConversion conversion){return expression;}
            var value=PreserveNonNullResult(conversion.Operand);
            if(value is not NativeSqlOperator{Operator:"IsNullValue",Operands:[var input,var fallback]} substitute){
                return conversion with{Operand=value};
            }
            // SQL Server は ISNULL の外側に CONVERT があると、同じ型でも結果列を NULL 許容とみなす。
            return substitute with{Operands=[Convert(input),Convert(fallback)]};

            NativeExpression Convert(NativeExpression operand)=>operand is NativeSqlConversion existing&&
                existing.Type==conversion.Type&&existing.Style==conversion.Style?operand:conversion with{Operand=operand};
        }

        internal SqlServer.SqlServerDiagramObjectFlags? ReadDiagramObjectFlags(MethodDeclarationSyntax method){
            var expression=method.ExpressionBody?.Expression
                ??(method.Body?.Statements is [ReturnStatementSyntax statement]?statement.Expression:null);
            if(expression is not InvocationExpressionSyntax invocation
                ||this.Symbol(invocation) is not IMethodSymbol{Name:"RestoreDiagramObjectFlags" or "DiagramObjectFlags",ContainingType:{} owner}
                ||owner.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SecurityFunctions"){return null;}
            if(invocation.ArgumentList.Arguments is [{NameColon:null,Expression:CollectionExpressionSyntax{Elements.Count:>0} entries}]){
                var flags=new List<SqlServer.SqlServerDiagramObjectFlags.Flag>(entries.Elements.Count);
                foreach(var entry in entries.Elements){
                    if(entry is not ExpressionElementSyntax{Expression:TupleExpressionSyntax{Arguments:[var objectName,var bit]}}
                        ||this.RestoreIdentifier(objectName.Expression) is not{} name
                        ||this.Model(bit.Expression).GetConstantValue(bit.Expression,cancellationToken).Value is not int value){
                        throw new Unsupported("NATIVE_SQL_FUNCTION","ダイアグラムのオブジェクト名とビット定義が不正です。",entry);
                    }
                    flags.Add(new(name,value));
                }
                return new(flags.ToArray());
            }
            throw new Unsupported("NATIVE_SQL_FUNCTION","ダイアグラムのオブジェクト名とビット定義が不正です。",invocation);
        }

        internal void RegisterScalarBody(IMethodSymbol method,string schema,string name){
            if(method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is not MethodDeclarationSyntax
                {Body.Statements:[ReturnStatementSyntax{Expression:InvocationExpressionSyntax call}]}||
                this.Symbol(call) is not IMethodSymbol{IsStatic:true,DeclaredAccessibility:Accessibility.Internal} helper||
                !(helper.Name=="__ImportedScalar_"+method.Name||helper.Name.StartsWith("__ImportedScalar_"+method.Name+"_",StringComparison.Ordinal))||
                !SymbolEqualityComparer.Default.Equals(helper.ContainingType,method.ContainingType.ContainingType)||
                call.ArgumentList.Arguments.Count!=method.Parameters.Length||helper.Parameters.Length!=method.Parameters.Length||
                helper.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is not MethodDeclarationSyntax definition){return;}
            for(var i=0;i<method.Parameters.Length;i++){
                var parameter=method.Parameters[i];
                if(helper.Parameters[i].Name!=parameter.Name||
                    !SymbolEqualityComparer.Default.Equals(this.Symbol(call.ArgumentList.Arguments[i].Expression),parameter)){return;}
            }
            this.scalarDefinitions.Add(method,definition);
            this.scalarHelperTargets.TryAdd(helper,(schema,name));
        }

        internal MethodDeclarationSyntax? ScalarDefinition(IMethodSymbol method)=>this.scalarDefinitions.GetValueOrDefault(method);

        internal NativeExpression ScalarBody(MethodDeclarationSyntax method,out ImmutableArray<NativeScalarStatement> program,out bool executeAsOwner){
            program=[];
            executeAsOwner=false;
            if(method.ExpressionBody is{} expression){return this.Expression(expression.Expression);}
            if(method.Body?.Statements is not {Count:>0} statements||statements[^1] is not ReturnStatementSyntax{Expression:{} returned}){
                throw new Unsupported("NATIVE_SQL_FUNCTION","スカラー関数には末尾の戻り値が必要です。",method);
            }
            executeAsOwner=this.IsOwnerGuard(statements[0]);
            var first=executeAsOwner?1:0;
            var body=statements.Skip(first).Take(statements.Count-first-1);
            if(body.Any(static statement=>statement.DescendantNodesAndSelf().Any(static node=>node is ForEachStatementSyntax))){
                return this.ScalarAssignmentBody(method,body,returned,out program);
            }
            var exits=new List<NativeExpression>();
            try{
                foreach(var statement in body){
                    switch(statement){
                        case IfStatementSyntax when this.NullExit(statement) is{} exit:exits.Add(this.Condition(exit));break;
                        case LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:{} initial} variable]}
                            when this.Model(variable).GetDeclaredSymbol(variable,cancellationToken) is ILocalSymbol local:
                            this.scalarLocals.Add(local,this.Expression(initial));
                            break;
                        case ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}:
                            var (target,value)=BindAssignment(assignment);
                            this.scalarLocals[target]=value;
                            break;
                        case IfStatementSyntax{Statement:{},Condition:{} condition} conditional:
                            var when=ReadBranch(conditional.Statement);
                            var otherwise=conditional.Else is{} otherwiseBranch?ReadBranch(otherwiseBranch.Statement)
                                :(when.Target,this.scalarLocals[when.Target]);
                            if(!SymbolEqualityComparer.Default.Equals(when.Target,otherwise.Item1)){
                                throw new Unsupported("NATIVE_SQL_FUNCTION","両方の分岐で同じローカル変数に代入する必要があります。",conditional);
                            }
                            this.scalarLocals[when.Target]=new NativeSqlOperator("Case",[this.Expression(condition),when.Value,otherwise.Item2]);
                            break;
                        default:throw new Unsupported("NATIVE_SQL_FUNCTION","この関数本体の文を SQL に変換できません。",statement);
                    }
                }
                return Enumerable.Reverse(exits).Aggregate(this.Expression(returned),static (rest,exit)=>new NativeSqlOperator("Case",[exit,new NativeConstantExpression(null),rest]));
            }finally{this.scalarLocals.Clear();}

            (ISymbol Target,NativeExpression Value) ReadBranch(StatementSyntax branch){
                if(branch is BlockSyntax{Statements:[var inner]}){branch=inner;}
                return branch is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}?BindAssignment(assignment)
                    :throw new Unsupported("NATIVE_SQL_FUNCTION","分岐にはローカル変数への代入が必要です。",branch);
            }
            (ISymbol Target,NativeExpression Value) BindAssignment(AssignmentExpressionSyntax assignment){
                if(!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)||this.Symbol(assignment.Left) is not ILocalSymbol local||!this.scalarLocals.ContainsKey(local)){
                    throw new Unsupported("NATIVE_SQL_FUNCTION","関数の代入先をローカル変数として解決できません。",assignment);
                }
                return (local,this.Expression(assignment.Right));
            }
        }

        private bool IsOwnerGuard(StatementSyntax statement)=>statement is ExpressionStatementSyntax{Expression:InvocationExpressionSyntax invocation}
            &&this.Symbol(invocation) is IMethodSymbol{IsStatic:true,Name:"RequireSqlServerOwnerExecution",Parameters.Length:0} guard
            &&guard.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SecurityFunctions";

        private NativeExpression ScalarAssignmentBody(MethodDeclarationSyntax method,IEnumerable<StatementSyntax> statements,ExpressionSyntax returned,
            out ImmutableArray<NativeScalarStatement> program){
            var names=method.ParameterList.Parameters.Select(static parameter=>parameter.Identifier.ValueText).ToHashSet(StringComparer.OrdinalIgnoreCase);
            try{
                var builder=ImmutableArray.CreateBuilder<NativeScalarStatement>();
                foreach(var statement in statements){builder.Add(BindStatement(statement,allowDeclare:true));}
                program=builder.ToImmutable();
                return this.Expression(returned);
            }finally{this.scalarLocals.Clear();}

            NativeScalarStatement BindStatement(StatementSyntax statement,bool allowDeclare=false){
                switch(statement){
                    case LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:{} initial} variable]} when allowDeclare
                        &&this.Model(variable).GetDeclaredSymbol(variable,cancellationToken) is ILocalSymbol local:{
                        var value=this.Expression(initial);
                        var sqlType=UnwrapNullable(local.Type).SpecialType switch{
                            SpecialType.System_Byte=>"tinyint",SpecialType.System_Int16=>"smallint",
                            SpecialType.System_Int32=>"int",SpecialType.System_Int64=>"bigint",
                            SpecialType.System_Decimal when value is NativeSqlConversion conversion
                                &&(conversion.Type is "money" or "smallmoney"||conversion.Type.StartsWith("decimal(",StringComparison.Ordinal))=>conversion.Type,
                            SpecialType.System_String when value is NativeSqlConversion text&&text.Type.StartsWith("varchar(",StringComparison.Ordinal)=>text.Type,
                            _=>throw new Unsupported("NATIVE_SQL_FUNCTION","ローカル変数の SQL 型を一意に特定できません。",variable)
                        };
                        string name;
                        var suffix=names.Count;
                        do{name="__local"+(++suffix).ToString(global::System.Globalization.CultureInfo.InvariantCulture);}while(!names.Add(name));
                        this.scalarLocals.Add(local,new NativeParameterExpression(name));
                        return new NativeScalarDeclare(name,sqlType,value);
                    }
                    case ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}:
                        return new NativeScalarSet(Target(assignment),this.Expression(assignment.Right));
                    case IfStatementSyntax conditional:
                        return new NativeScalarIf(this.Condition(conditional.Condition),BindBranch(conditional.Statement),
                            conditional.Else is{} otherwise?BindBranch(otherwise.Statement):[]);
                    case ForEachStatementSyntax loop:
                        return BindSelect(loop);
                    default:throw new Unsupported("NATIVE_SQL_FUNCTION","この文を SQL の代入処理へ変換できません。",statement);
                }
            }

            ImmutableArray<NativeScalarStatement> BindBranch(StatementSyntax branch)=>
                branch is BlockSyntax block?block.Statements.Select(statement=>BindStatement(statement)).ToImmutableArray():[BindStatement(branch)];

            string Target(AssignmentExpressionSyntax assignment){
                if(assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)&&this.Symbol(assignment.Left) is ILocalSymbol local
                    &&this.scalarLocals.TryGetValue(local,out var variable)&&variable is NativeParameterExpression target){return target.Name;}
                throw new Unsupported("NATIVE_SQL_FUNCTION","関数の代入先をローカル変数として解決できません。",assignment);
            }

            NativeScalarSelectAssignment BindSelect(ForEachStatementSyntax loop){
                // 行ごとの式の中でほかの表を読む行は、結果の列の形で書かれている。
                var query=this.Query(loop.Expression);
                if(query.Stages.LastOrDefault() is not NativeSelect projection||query.Stages.Any(static stage=>stage is NativeOrder or NativeTake)
                    ||this.Model(loop).GetDeclaredSymbol(loop,cancellationToken) is not ILocalSymbol item
                    ||loop.Statement is not BlockSyntax block||block.Statements.Count!=projection.Columns.Length||block.Statements.Count==0){
                    throw new Unsupported("NATIVE_SQL_FUNCTION","SELECT の結果を順にローカル変数へ代入する形が必要です。",loop);
                }
                var targets=ImmutableArray.CreateBuilder<string>();
                for(var index=0;index<block.Statements.Count;index++){
                    if(block.Statements[index] is not ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment} statement){
                        throw new Unsupported("NATIVE_SQL_FUNCTION","SELECT の行はローカル変数への代入だけに使用できます。",block.Statements[index]);
                    }
                    var target=Target(assignment);
                    var value=assignment.Right;
                    if(block.Statements.Count>1){
                        if(value is not MemberAccessExpressionSyntax member||member.Name.Identifier.ValueText!=projection.Columns[index].Name){
                            throw new Unsupported("NATIVE_SQL_FUNCTION","SELECT の結果列は射影の順に代入してください。",statement);
                        }
                        value=member.Expression;
                    }
                    if(value is not IdentifierNameSyntax||!SymbolEqualityComparer.Default.Equals(this.Symbol(value),item)||targets.Contains(target)){
                        throw new Unsupported("NATIVE_SQL_FUNCTION","SELECT の各列は異なるローカル変数へ列順に代入してください。",statement);
                    }
                    targets.Add(target);
                }
                foreach(var reference in loop.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()){
                    if(this.Symbol(reference) is ILocalSymbol local&&this.scalarLocals.TryGetValue(local,out var variable)
                        &&variable is NativeParameterExpression target&&targets.Contains(target.Name)){
                        throw new Unsupported("NATIVE_SQL_FUNCTION","同じ SELECT で代入先の変数を参照できません。",reference);
                    }
                }
                return new(query,targets.ToImmutable());
            }
        }

        private NativeExpression? TryBindIntegerSwitch(SwitchExpressionSyntax selection){
            var subject=selection.GoverningExpression;
            var type=this.Model(subject).GetTypeInfo(subject,cancellationToken).Type;
            if(subject is not IdentifierNameSyntax||type is null||UnwrapNullable(type).SpecialType is not
                (SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64)){
                return null;
            }
            var arms=selection.Arms;
            if(arms.Count<2||arms[^1].Pattern is not DiscardPatternSyntax||arms.Any(static arm=>arm.WhenClause is not null)){return null;}
            var input=this.Expression(subject);
            var cases=ImmutableArray.CreateBuilder<NativeExpression>();
            for(var index=0;index<arms.Count-1;index++){
                var arm=arms[index];
                if(arm.Pattern is not ConstantPatternSyntax pattern){return null;}
                var value=this.Model(pattern.Expression).GetConstantValue(pattern.Expression,cancellationToken);
                if(!value.HasValue||value.Value is not (null or byte or short or int or long)){return null;}
                cases.Add(new NativeBinaryExpression("==",input,new NativeConstantExpression(value.Value)));
                cases.Add(this.Expression(arm.Expression));
            }
            cases.Add(this.Expression(arms[^1].Expression));
            return new NativeSqlOperator("IntegerSwitch",cases.ToImmutable());
        }

        private NativeExpression Expression(ExpressionSyntax expression){
            if(this.Model(expression).GetConstantValue(expression,cancellationToken).HasValue is false&&this.PlainExpression(expression) is{} plain){return plain;}
            if(this.procedureWindow is not null&&this.StatementExpression(expression) is{} statementValue){return statementValue;}
            if(this.FlowExpression(expression) is{} flowValue){return flowValue;}
            var constant=this.Model(expression).GetConstantValue(expression,cancellationToken);
            // SQL の数字だけの定数は、int に入らなければ decimal になる。C# の long と同じ計算になるように型を付ける。
            if(constant.Value is long and(<int.MinValue or >int.MaxValue)){return new NativeSqlConversion("bigint",new NativeConstantExpression(constant.Value));}
            if(constant.HasValue){return new NativeConstantExpression(constant.Value);}
            if(expression is ParenthesizedExpressionSyntax p){return this.Expression(p.Expression);}
            if(this.procedurePrintOutput is{} output&&expression is ConditionalAccessExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax receiver,WhenNotNull:MemberBindingExpressionSyntax member}
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(receiver.Expression),output)
                &&this.Symbol(receiver) is IPropertySymbol{Name:"Error"} error&&error.ContainingType.ToDisplayString()=="Seamless.Database.ISqlProcedureOutput"
                &&this.Symbol(member) is IPropertySymbol field&&field.ContainingType.ToDisplayString()=="Seamless.Database.SqlProcedureError"
                &&field.Name is "Number" or "Severity" or "State" or "Procedure" or "Line" or "Message"){
                return new NativeSqlOperator("Error"+field.Name,[]);
            }
            if(this.procedureOutputArgument is not null&&expression is MemberAccessExpressionSyntax controlMember
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(controlMember.Expression),this.procedurePrintOutput)
                &&this.Symbol(controlMember) is IPropertySymbol controlProperty){
                return (controlProperty.ContainingType.ToDisplayString(),controlProperty.Name) switch{
                    ("Seamless.Database.ISqlProcedureControl","TransactionState")=>new NativeSqlOperator("TransactionState",[]),
                    ("Seamless.Database.ISqlProcedureControl","CurrentUser")=>new NativeSqlOperator("CurrentUser",[]),
                    ("Seamless.Database.ISqlProcedureWriter","LastIdentity")=>new NativeSqlOperator("LastIdentity",[]),
                    _=>throw new Unsupported("NATIVE_SQL_PROCEDURE","書き込み手続きの状態参照を SQL Server に復元できません。",controlMember)
                };
            }
            if(expression is IdentifierNameSyntax&&this.Symbol(expression) is ILocalSymbol local&&this.scalarLocals.TryGetValue(local,out var boundLocal)){return boundLocal;}
            if(expression is BinaryExpressionSyntax coalesce&&coalesce.IsKind(SyntaxKind.CoalesceExpression)){
                var left=this.Expression(coalesce.Left);
                if(coalesce.Right is ThrowExpressionSyntax&&left is NativeConstantExpression{Value:not null}){return left;}
                return new NativeSqlOperator("Coalesce",[left,this.Expression(coalesce.Right)]);
            }
            if(expression is SwitchExpressionSyntax selection&&(this.TryBindIntegerSwitch(selection)??this.BitSwitch(selection)) is{} choice){return choice;}
            if(expression is CastExpressionSyntax cast){
                var source=this.Model(cast.Expression).GetTypeInfo(cast.Expression,cancellationToken).Type;
                var target=this.Model(cast.Type).GetTypeInfo(cast.Type,cancellationToken).Type;
                if(source is not null&&target is not null){
                    var from=UnwrapNullable(source).SpecialType;var to=UnwrapNullable(target).SpecialType;
                    if(SymbolEqualityComparer.Default.Equals(source,UnwrapNullable(target))||SymbolEqualityComparer.Default.Equals(source,target)){
                        return this.Expression(cast.Expression);
                    }
                    if(to==SpecialType.System_Boolean&&UnwrapNullable(source).ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit"){
                        var value=this.Expression(cast.Expression);
                        return value is NativeColumnExpression?value:new NativeSqlConversion("bit",value);
                    }
                    if(to==SpecialType.System_Decimal&&(MoneyStorage(source) is not null||SqlServer.Types.FixedDecimal.IsType(UnwrapNullable(source)))){
                        return this.Expression(cast.Expression);
                    }
                    if(from==SpecialType.System_Decimal&&MoneyStorage(target) is{} moneyStorage){
                        var value=this.Expression(cast.Expression);
                        if(value is NativeSqlConversion moneyConversion&&moneyConversion.Type==moneyStorage){return value;}
                        return new NativeSqlConversion(moneyStorage,value);
                    }
                    if(from==SpecialType.System_Decimal&&SqlServer.Types.FixedDecimal.ReadFormat(UnwrapNullable(target),compilation) is{} numeric){
                        return new NativeSqlConversion(FormattableString.Invariant($"decimal({numeric.Precision},{numeric.Scale})"),this.Expression(cast.Expression));
                    }
                    if(to is SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
                        &&cast.Expression is InvocationExpressionSyntax conversionCall&&this.BindSqlOperator(conversionCall) is NativeSqlConversion conversion
                        &&conversion.Type==(to switch{SpecialType.System_Byte=>"tinyint",SpecialType.System_Int16=>"smallint",SpecialType.System_Int32=>"int",_=>"bigint"})){
                        return conversion;
                    }
                    // SQL サーバーの補助演算に渡す拡大変換。縮小や C# の非チェック変換は以前と同様に失敗にする。
                    if((from is SpecialType.System_Int16 or SpecialType.System_Byte)&&to==SpecialType.System_Int32){
                        return new NativeSqlConversion("int",this.Expression(cast.Expression));
                    }
                    if((from is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_Byte)&&to==SpecialType.System_Int64){
                        return new NativeSqlConversion("bigint",this.Expression(cast.Expression));
                    }
                    if(from==SpecialType.System_Single&&to==SpecialType.System_Double){
                        return new NativeSqlConversion("float",this.Expression(cast.Expression));
                    }
                    if(to==SpecialType.System_Single&&from is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_Decimal){
                        return new NativeSqlConversion("real",this.Expression(cast.Expression));
                    }
                    if(to==SpecialType.System_Decimal&&from is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_Int64 or SpecialType.System_Byte){
                        var type=from switch{SpecialType.System_Int64=>"decimal(19,0)",SpecialType.System_Int32=>"decimal(10,0)",
                            SpecialType.System_Int16=>"decimal(5,0)",_=>"decimal(3,0)"};
                        return new NativeSqlConversion(type,this.Expression(cast.Expression));
                    }
                }
            }
            if(expression is CastExpressionSyntax otherCast&&this.StatementCast(otherCast) is{} converted){return converted;}
            if(expression is IdentifierNameSyntax&&this.Symbol(expression) is IParameterSymbol parameter){
                if(this.procedurePrintOutput is not null&&!SymbolEqualityComparer.Default.Equals(parameter,this.procedureOutputArgument)){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","PRINT の値として制御インターフェースそのものは使えません。",expression);
                }
                return this.singletonRows.Contains(parameter)?this.RowColumn("Value",parameter):new NativeParameterExpression(parameter.Name);
            }
            if(this.TryColumnPath(expression,out var column,out var row)){return this.RowColumn(column,row);}
            if(expression is IsPatternExpressionSyntax{Pattern:ConstantPatternSyntax{Expression:LiteralExpressionSyntax{RawKind:(int)SyntaxKind.NullLiteralExpression}}} isNull){
                return new NativeSqlOperator("IsNull",[this.Expression(isNull.Expression)]);
            }
            if(expression is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.EqualsExpression,Right:LiteralExpressionSyntax{RawKind:(int)SyntaxKind.TrueLiteralExpression}} predicate
                &&this.Model(predicate.Left).GetTypeInfo(predicate.Left,cancellationToken).Type is{} predicateType
                &&UnwrapNullable(predicateType).SpecialType==SpecialType.System_Boolean){
                return this.Expression(predicate.Left);
            }
            if(expression is BinaryExpressionSyntax binary&&binary.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression){
                var type=this.Model(binary.Left).GetTypeInfo(binary.Left).Type;
                var isText=type?.SpecialType==SpecialType.System_String;
                if(isText&&binary.Kind() is not(SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression)){throw new Unsupported("NATIVE_UNSUPPORTED_TEXT_OPERATOR","Only ordinal text equality is supported at this stage.",binary);}
                var op=binary.OperatorToken.Text;
                if(binary.Kind() is SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression){
                    if(type is null||UnwrapNullable(type).SpecialType!=SpecialType.System_Boolean){
                        throw new Unsupported("NATIVE_UNSUPPORTED_EXPRESSION","ビット演算を書き出せません。",binary);
                    }
                    op=binary.IsKind(SyntaxKind.BitwiseAndExpression)?"&&":"||";
                }
                return new NativeBinaryExpression(op,this.Expression(binary.Left),this.Expression(binary.Right)){OrdinalText=isText};
            }
            if(expression is PrefixUnaryExpressionSyntax unary&&unary.Kind() is SyntaxKind.LogicalNotExpression or SyntaxKind.UnaryMinusExpression){return new NativeUnaryExpression(unary.OperatorToken.Text,this.Expression(unary.Operand));}
            if(expression is InvocationExpressionSyntax call){
                if(this.BindSqlComparison(call) is{} comparison){return comparison;}
                if(this.BindGroupedAggregate(call) is{} aggregate){return aggregate;}
                if(this.BindSqlOperator(call) is{} operation){return operation;}
                if(this.Symbol(call) is IMethodSymbol function&&this.StatementCall(call,function) is{} known){return known;}
                throw new Unsupported("NATIVE_UNSUPPORTED_CALL","この関数の呼び出しは、SQL へ直せません。 "+this.Symbol(call)?.ToDisplayString(),call);
            }
            throw new Unsupported("NATIVE_UNSUPPORTED_EXPRESSION","Unsupported native expression: "+expression.Kind(),expression);
        }

        private NativeExpression CaseValue(ExpressionSyntax expression){
            // CASE の他の枝から SQL Server が型を推論するため、生成された (T?)null は SQL の NULL とする。
            var value=expression;
            while(true){
                if(value is ParenthesizedExpressionSyntax parenthesized){value=parenthesized.Expression;continue;}
                if(value is CastExpressionSyntax cast&&this.Model(cast.Type).GetTypeInfo(cast.Type,cancellationToken).Type is{} target
                    &&(target.IsReferenceType||!SymbolEqualityComparer.Default.Equals(target,UnwrapNullable(target)))){
                    value=cast.Expression;
                    continue;
                }
                return value.IsKind(SyntaxKind.NullLiteralExpression)?new NativeConstantExpression(null):this.Expression(expression);
            }
        }

        private NativeQuery SqlSubquerySource(ExpressionSyntax source){
            var outer=this.activeRow;
            this.subqueryRows.Add(outer);
            this.activeRow=null;
            try{
                foreach(var name in source.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()){
                    if(this.Symbol(name) is IParameterSymbol{ContainingSymbol:IMethodSymbol{MethodKind:MethodKind.AnonymousFunction}} parameter
                        &&parameter.DeclaringSyntaxReferences.Any(reference=>!source.Span.Contains(reference.Span))
                        // 再帰の行の集まりは、外側の行ではなく、名前の付いた問い合わせとして読む。
                        &&!(this.recursiveSource is{} recursive&&SymbolEqualityComparer.Default.Equals(recursive.Parameter,parameter))
                        &&!this.subqueryRows.Any(row=>SymbolEqualityComparer.Default.Equals(row,parameter))){
                        throw new Unsupported("NATIVE_SQL_SUBQUERY","副問い合わせの外側の行を SQL の参照先へ対応付けられません。",name);
                    }
                }
                return this.Query(source);
            }finally{
                this.activeRow=outer;
                this.subqueryRows.RemoveAt(this.subqueryRows.Count-1);
            }
        }

        private NativeColumnExpression RowColumn(string column,ISymbol? row){
            if(row is not null){
                for(var index=this.subqueryRows.Count-1;index>=0;index--){
                    if(SymbolEqualityComparer.Default.Equals(this.subqueryRows[index],row)){
                        return new(column){OuterDepth=this.subqueryRows.Count-index};
                    }
                }
                if(this.groupRows.ContainsValue(row)&&!SymbolEqualityComparer.Default.Equals(this.activeRow,row)){
                    throw new Unsupported("NATIVE_SQL_SUBQUERY","まとめた行の列 "+column+" を、ここからは SQL で参照できません。",row.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken));
                }
            }
            return new(column);
        }

        private NativeExpression? BindSqlOperator(InvocationExpressionSyntax call){
            const string Functions="Seamless.Database.SqlServer.Functions.";
            // C# の桁調整と金額変換で使う CLR decimal への中間変換を、元の SQL の変換に戻す。
            ExpressionSyntax FloatingConversionOperand(ExpressionSyntax expression){
                if(expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var converted]} conversion
                    &&this.Symbol(conversion) is IMethodSymbol{Name:"ToDecimal"} helper
                    &&helper.ContainingType.ToDisplayString()==Functions+"ConversionFunctions"){
                    return converted.Expression;
                }
                return expression;
            }
            if(this.Symbol(call) is not IMethodSymbol method){return null;}
            var args=call.ArgumentList.Arguments;
            var owner=method.ContainingType.ToDisplayString();
            if(this.scalarHelperTargets.TryGetValue(method,out var scalarTarget)){
                return new NativeScalarCall(scalarTarget.Schema,scalarTarget.Name,args.Select(argument=>this.Expression(argument.Expression)).ToImmutableArray());
            }
            if(method.ContainingType.IsExtension
                &&method.ContainingType.ExtensionParameter?.Type is{} receiver&&DatabaseSqlNames.ReceiverSchema(receiver) is string schema
                &&DatabaseSqlNames.Of(method) is var routineName
                &&(this.RoutineSignature(schema,routineName)??ScalarSignature(method,schema,routineName))?.ReturnSqlType is not null){
                return new NativeScalarCall(schema,routineName,args.Select(argument=>this.Expression(argument.Expression)).ToImmutableArray());
            }
            switch(owner){
                case "Seamless.Database.SqlXmlValue" when method.Name=="ToText"&&args is [var xmlValue]:
                    return this.Expression(xmlValue.Expression);
                case "Seamless.Database.SqlXmlValue" when method.Name=="FromText"&&args is [var xmlTextArgument]:
                    if(xmlTextArgument.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var typedXml]}
                        &&this.Symbol(xmlTextArgument.Expression) is IMethodSymbol{Name:"ToText"} xmlToText
                        &&SymbolEqualityComparer.Default.Equals(method.ContainingType,xmlToText.ContainingType)){
                        return this.Expression(typedXml.Expression);
                    }
                    return new NativeSqlConversion("xml",this.Expression(xmlTextArgument.Expression));
                case Functions+"SqlSubquery" when method.Name=="Scalar"&&args is [var scalar]
                    &&(method.ReturnType.IsReferenceType||!SymbolEqualityComparer.Default.Equals(method.ReturnType,UnwrapNullable(method.ReturnType))):
                    var scalarQuery=this.SqlSubquerySource(scalar.Expression);
                    if(scalarQuery.Stages.LastOrDefault(stage=>stage is NativeSelect or NativeAggregate or NativeJoin or NativeGroup)
                        is not (NativeSelect{Columns.Length:1} or NativeAggregate)){
                        throw new Unsupported("NATIVE_SQL_SUBQUERY","スカラー副問い合わせは単一列を返す必要があります。",scalar);
                    }
                    return new NativeScalarQuery(scalarQuery);
                case "System.Linq.Enumerable" when method.Name=="Any"&&method.ReducedFrom is null&&args is [var any]:
                    return new NativeSqlOperator("Exists",[new NativeScalarQuery(this.SqlSubquerySource(any.Expression))]);
                case Functions+"SecurityFunctions":
                    return (method.Name,args.Count) switch{
                        ("GeneratedRoutineRole" or "GeneratedRoutineFixedRole",1)=>new NativeSqlOperator("IsRoleMember",[this.Expression(args[0].Expression)]),
                        ("GeneratedRoutineIsMember",1)=>new NativeSqlOperator("IsMember",[this.Expression(args[0].Expression)]),
                        ("GeneratedRoutineSessionValue",1)=>new NativeSqlOperator("SessionContext",[this.Expression(args[0].Expression)]),
                        ("GeneratedRoutineUserName",0)=>new NativeSqlOperator("UserName",[]),
                        ("GeneratedRoutineOriginalLogin",0)=>new NativeSqlOperator("OriginalLogin",[]),
                        _=>null
                    };
                case Functions+"SqlCompare" when method.Name=="In"&&args is [{Expression:ArrayCreationExpressionSyntax{Initializer:{} values}}]
                    &&values.Expressions.Count>0:
                    return values.Expressions.Select(this.Expression).Aggregate(static (left,right)=>new NativeBinaryExpression("||",left,right));
                case Functions+"SqlCompare" when method.Name=="VariantUnicodeEquals"&&args is [var variantInput,var unicodeInput,var variantCollation]
                    &&this.Model(variantCollation.Expression).GetConstantValue(variantCollation.Expression,cancellationToken).Value is string variantCollationName:
                    return new NativeSqlOperator("VariantUnicodeEqual",[
                        this.Expression(variantInput.Expression),this.Expression(unicodeInput.Expression),new NativeConstantExpression(variantCollationName)]);
                case Functions+"SqlRollup" when method.Name is "Grouping" or "Value"&&args.Count>=2:
                    if(this.Symbol(args[0].Expression) is{} rollup&&this.rollupGroups.TryGetValue(rollup,out var grouping)
                        &&Integer(args[1].Expression) is{} index&&index>=0&&index<grouping.Keys.Length){
                        var key=grouping.Keys[index];
                        if(method.Name=="Grouping"){return new NativeSqlOperator("Grouping",[key]);}
                        if(args is [_,_,{Expression:ParenthesizedLambdaExpressionSyntax{ParameterList.Parameters.Count:0,ExpressionBody:{} value}}]
                            &&this.Expression(value)==key){return key;}
                    }
                    return null;
                case Functions+"SqlLike" when method.Name is "IsMatch" or "IsUnicodeMatch"&&args is [var likeValue,var pattern,var lookup,var escape]:
                    if(lookup.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var collation]} collationLookup
                        &&this.Symbol(collationLookup) is IMethodSymbol{ Name:"Get" } get&&get.ContainingType.ToDisplayString()==Functions+"SqlCollation"
                        &&this.Model(collation.Expression).GetConstantValue(collation.Expression,cancellationToken).Value is string name
                        &&this.Model(escape.Expression).GetConstantValue(escape.Expression,cancellationToken) is {HasValue:true} escapeValue){
                        return new NativeSqlOperator(method.Name=="IsMatch"?"AnsiLike":"Like",[this.Expression(likeValue.Expression),this.Expression(pattern.Expression),
                            this.LikeCollation(likeValue.Expression,pattern.Expression,name),new NativeConstantExpression(escapeValue.Value)]);
                    }
                    return null;
                case Functions+"SqlArithmetic":
                    if(method.Name=="IsNullResult"&&args is [var marked]&&
                        this.Expression(marked.Expression) is NativeSqlOperator{Operator:"Coalesce",Operands.Length:2} coalesce){
                        return coalesce with{Operator="IsNullValue"};
                    }
                    if(method.Name is "Add" or "Subtract" or "Multiply" or "Divide" or "Concat"&&args.Count==2){
                        var operation=method.Name=="Multiply"&&this.IsOpenMultiply(args[0].Expression,args[1].Expression)?NativeSqlOperator.OpenMultiply:method.Name;
                        return new NativeSqlOperator(operation,[this.Expression(args[0].Expression),this.Expression(args[1].Expression)]);
                    }
                    if(method.Name=="FitTruncated"&&args is [var input,var precision,var scale]
                        &&Integer(precision.Expression) is{} p&&Integer(scale.Expression) is{} s&&p is >=1 and <=38&&s>=0&&s<=p){
                        var value=this.Expression(FloatingConversionOperand(input.Expression));
                        return new NativeSqlConversion($"decimal({p},{s})",new NativeSqlOperator("Round",[value,new NativeConstantExpression(s),new NativeConstantExpression(1)]));
                    }
                    break;
                case Functions+"SqlServerUdtBinary" when method.Name is "ToBinary" or "Hierarchy" or "Geometry" or "Geography"&&args is [var sqlServerValue]:
                    return this.Expression(sqlServerValue.Expression);
                case Functions+"SqlHierarchyFunctions" when method.Name=="GetAncestor"&&args is [var hierarchy,var levels]
                    &&this.Expression(hierarchy.Expression) is NativeColumnExpression ancestorColumn:
                    return new NativeSqlOperator("HierarchyAncestor",[ancestorColumn,this.Expression(levels.Expression)]);
                case Functions+"SqlHierarchyFunctions" when method.Name=="ToPath"&&args is [var hierarchyPath]
                    &&this.Expression(hierarchyPath.Expression) is NativeColumnExpression pathColumn:
                    return new NativeSqlOperator("HierarchyPath",[pathColumn]);
                case Functions+"MathematicalFunctions" when method.Name=="Round"&&args.Count is 2 or 3:
                    return new NativeSqlOperator("Round",args.Select(arg=>this.Expression(arg.Expression)).ToImmutableArray());
                case Functions+"StringFunctions" when method.Name is "Left" or "Right"&&args is [var textInput,var textLength]:
                    var lengthValue=this.Expression(textLength.Expression);
                    // SQL Server は定数の長さから LEFT/RIGHT の結果列長を決める。
                    if(lengthValue is NativeSqlConversion{Type:"bigint",Operand:NativeConstantExpression{Value:int} originalLength}){
                        lengthValue=originalLength;
                    }
                    return new NativeSqlOperator(method.Name,[this.Expression(textInput.Expression),lengthValue]);
                case Functions+"StringFunctions" when method.Name=="Substring"&&args.Count==3:
                    return new NativeSqlOperator(method.Name,args.Select(arg=>this.Expression(arg.Expression)).ToImmutableArray());
                case Functions+"StringFunctions" when method.Name=="Len"&&args.Count==1:
                    return new NativeSqlOperator("Len",[this.Expression(args[0].Expression)]);
                case Functions+"StringFunctions" when method.Name=="Concat"&&args.Count is >=2 and <=254:
                    return new NativeSqlOperator("ConcatStrings",args.Select(arg=>this.Expression(arg.Expression)).ToImmutableArray());
                case Functions+"StringFunctions" when method.Name=="Replicate"&&args.Count==2:
                    return new NativeSqlOperator(method.Name,args.Select(arg=>this.Expression(arg.Expression)).ToImmutableArray());
                case Functions+"StringFunctions" when method.Name is "LTrim" or "RTrim"&&args.Count==1:
                    return new NativeSqlOperator(method.Name,[this.Expression(args[0].Expression)]);
                case Functions+"StringFunctions" when method.Name=="Replace"&&args is [var replacementText,var patternText,var replacementValue,var replaceCollationArgument]
                    &&replaceCollationArgument.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var collationName]} lookup
                    &&this.Symbol(lookup) is IMethodSymbol{Name:"Get"} collationMethod&&collationMethod.ContainingType.ToDisplayString()==Functions+"SqlCollation"
                    &&this.Model(collationName.Expression).GetConstantValue(collationName.Expression,cancellationToken).Value is string replaceCollation:
                    var collated=new NativeSqlOperator("Collate",[this.Expression(replacementText.Expression),new NativeConstantExpression(replaceCollation)]);
                    return new NativeSqlOperator(method.Name,[collated,this.Expression(patternText.Expression),this.Expression(replacementValue.Expression)]);
                case Functions+"XmlFunctions" when args.Count>=2
                    &&(method.Parameters[0].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?')=="global::Seamless.Database.SqlServer.Functions.SqlXmlNode"
                        ||args[0].Expression is InvocationExpressionSyntax xmlText&&this.Symbol(xmlText) is IMethodSymbol{Name:"ToText"} xmlMethod
                        &&xmlMethod.ContainingType.ToDisplayString()=="Seamless.Database.SqlXmlValue"
                        ||this.Symbol(args[0].Expression) is IPropertySymbol xmlColumn
                        &&SqlColumnDeclarations.Read(xmlColumn,compilation)?.SqlTypeName is "xml")
                    &&this.Model(args[1].Expression).GetConstantValue(args[1].Expression,cancellationToken).Value is string xquery:
                    if(method.Name is "Exist" or "Query"&&args.Count==2){return new NativeSqlOperator("Xml"+method.Name,[this.Expression(args[0].Expression),new NativeConstantExpression(xquery)]);}
                    var xmlType=method.Name switch{
                        "IntegerValue" when args.Count==2=>"int",
                        "MoneyValue" when args.Count==2=>"money",
                        "BitValue" when args.Count==2=>"bit",
                        "DecimalValue" when args.Count==4&&Integer(args[2].Expression) is >=1 and <=38 and var xmlPrecision
                            &&Integer(args[3].Expression) is >=0 and var xmlScale&&xmlScale<=xmlPrecision=>FormattableString.Invariant($"decimal({xmlPrecision},{xmlScale})"),
                        "UnicodeValue" when args.Count==3&&Integer(args[2].Expression) is (-1 or >=1 and <=4000) and var xmlWidth
                            =>"nvarchar("+(xmlWidth==-1?"max":Convert.ToString(xmlWidth,global::System.Globalization.CultureInfo.InvariantCulture))+")",
                        _=>null
                    };
                    return xmlType is null?null:new NativeSqlOperator("XmlValue",[this.Expression(args[0].Expression),new NativeConstantExpression(xquery),new NativeConstantExpression(xmlType)]);
                case Functions+"StringFunctions" when method.Name=="DataLength"&&args is [var lengthInput,var unicodeFlag,_]
                    &&this.Model(unicodeFlag.Expression).GetConstantValue(unicodeFlag.Expression,cancellationToken).Value is false
                    &&this.Symbol(lengthInput.Expression) is ILocalSymbol variable&&this.scalarLocals.ContainsKey(variable):
                    return new NativeSqlOperator(method.Name,[this.Expression(lengthInput.Expression)]);
                case Functions+"ConversionFunctions":
                    if(method.Name=="ToMoney"&&args is [var moneyValue,var smallMoney]
                        &&this.Model(smallMoney.Expression).GetConstantValue(smallMoney.Expression,cancellationToken).Value is bool small){
                        return new NativeSqlConversion(small?"smallmoney":"money",this.Expression(FloatingConversionOperand(moneyValue.Expression)));
                    }
                    if(method.Name=="TruncateAnsi"&&args is [var ansiValue,var ansiLength]&&Integer(ansiLength.Expression) is >=1 and <=8000 and var ansiWidth){
                        return new NativeSqlConversion($"varchar({ansiWidth})",this.Expression(ansiValue.Expression));
                    }
                    if(method.Name is "IntegerToUnicodeString" or "TruncateUnicode"&&args is [var unicodeValue,var unicodeLength]
                        &&Integer(unicodeLength.Expression) is >=1 and <=4000 and var unicodeWidth){
                        return new NativeSqlConversion($"nvarchar({unicodeWidth})",this.Expression(unicodeValue.Expression));
                    }
                    if(method.Name=="IntegerToString"&&args is [var integerInput,var integerLength]&&Integer(integerLength.Expression) is >=1 and <=8000 and var width){
                        return new NativeSqlConversion($"varchar({width})",this.Expression(integerInput.Expression));
                    }
                    if(method.Name is "FixedAnsi" or "FixedUnicode"&&args is [var fixedValue,var fixedLength]&&Integer(fixedLength.Expression) is >=1 and <=8000 and var fixedWidth){
                        return new NativeSqlConversion($"{(method.Name=="FixedUnicode"?"nchar":"char")}({fixedWidth})",this.Expression(fixedValue.Expression));
                    }
                    if(method.Name=="StringToInt64"&&args is [var integerText]){
                        return new NativeSqlConversion("bigint",this.Expression(integerText.Expression));
                    }
                    var smallMoneyInput=method.Name=="MoneyToInteger"&&args.Count==5
                        ?this.Model(args[4].Expression).GetConstantValue(args[4].Expression,cancellationToken).Value as bool?:null;
                    if((method.Name=="ToInteger"&&args.Count==4||smallMoneyInput.HasValue)&&args is [var number,var minimum,var maximum,var sqlType,..]
                        &&this.Model(sqlType.Expression).GetConstantValue(sqlType.Expression,cancellationToken).Value is string typeName
                        &&IntegerLimit(minimum.Expression) is{} lower&&IntegerLimit(maximum.Expression) is{} upper
                        &&(typeName,lower,upper) is ("bigint",long.MinValue,long.MaxValue) or ("int",int.MinValue,int.MaxValue)
                            or ("smallint",short.MinValue,short.MaxValue) or ("tinyint",0,byte.MaxValue)){
                        var value=number.Expression;
                        if(smallMoneyInput is{} convertsSmallMoney){
                            var storage=convertsSmallMoney?"smallmoney":"money";
                            var operand=this.Expression(value);
                            var money=operand is NativeSqlConversion conversion&&conversion.Type==storage?operand:new NativeSqlConversion(storage,operand);
                            return new NativeSqlConversion(typeName,money);
                        }
                        if(value is CastExpressionSyntax {Expression:InvocationExpressionSyntax integer} numericCast
                            &&this.Model(numericCast.Type).GetTypeInfo(numericCast.Type,cancellationToken).Type is{} castType
                            &&UnwrapNullable(castType).SpecialType==SpecialType.System_Decimal
                            &&this.Symbol(integer) is IMethodSymbol {Name:"StringToInt64"} fromText
                            &&fromText.ContainingType.ToDisplayString()==owner){value=integer;}
                        return new NativeSqlConversion(typeName,this.Expression(value));
                    }
                    if(method.Name=="BitToInteger"&&args is [var bit]){return new NativeSqlConversion("int",this.Expression(bit.Expression));}
                    if(method.Name=="Truncate"&&args is [var literal,var limit]&&Integer(limit.Expression) is >=0 and var length
                        &&this.Model(literal.Expression).GetConstantValue(literal.Expression,cancellationToken).Value is string constantValue){
                        return new NativeConstantExpression(constantValue[..Math.Min(length,constantValue.Length)]);
                    }
                    if(method.Name=="Truncate"&&args is [var binaryText,var binaryLimit]&&Integer(binaryLimit.Expression) is >=1 and <=4000 and var binaryWidth
                        &&binaryText.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var bytes,var unicode,var binaryCollation]} binaryDecode
                        &&this.Symbol(binaryDecode) is IMethodSymbol{Name:"BinaryToString"} binaryMethod&&binaryMethod.ContainingType.ToDisplayString()==owner
                        &&this.Model(unicode.Expression).GetConstantValue(unicode.Expression,cancellationToken).Value is true
                        &&binaryCollation.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var binaryCollationName]} binaryCollationCall
                        &&this.Symbol(binaryCollationCall) is IMethodSymbol{Name:"Get"} binaryCollationMethod
                        &&binaryCollationMethod.ContainingType.ToDisplayString()==Functions+"SqlCollation"
                        &&this.Model(binaryCollationName.Expression).GetConstantValue(binaryCollationName.Expression,cancellationToken).Value is string unicodeCollation){
                        return new NativeSqlOperator("CollateUnicodeBinary",[
                            new NativeSqlConversion($"nvarchar({binaryWidth})",this.Expression(bytes.Expression)),new NativeConstantExpression(unicodeCollation)]);
                    }
                    if(method.Name=="Truncate"&&args is [var text,var capacity]&&Integer(capacity.Expression) is >=1 and <=4000 and var size
                        &&text.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var inputDate,var temporalType,var format,var temporalPrecision]} dateText
                        &&this.Symbol(dateText) is IMethodSymbol toText&&toText.Name=="DateTimeToString"&&toText.ContainingType.ToDisplayString()==owner
                        &&this.Symbol(temporalType.Expression) is IFieldSymbol{Name:"DateTime"} kind&&kind.ContainingType.ToDisplayString()==Functions+"SqlTemporalType"
                        &&Integer(format.Expression) is 111&&Integer(temporalPrecision.Expression) is 3 or 7){
                        return new NativeSqlConversion($"nvarchar({size})",this.Expression(inputDate.Expression),111);
                    }
                    break;
                case Functions+"SystemFunctions" when method.Name=="Decompress"&&args is [var compressed]:
                    return new NativeSqlOperator("Decompress",[this.Expression(compressed.Expression)]);
                case Functions+"SqlTemporal" when method.Name=="FromDateOnly"&&args is [var dateOnly]:
                    return this.Expression(dateOnly.Expression);
                case Functions+"SqlTemporal" when method.Name is "ToDate" or "ToDateOnly"&&args is [var dateTime]:
                    if(dateTime.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var originalDate]} dateInput
                        &&this.Symbol(dateInput) is IMethodSymbol{Name:"FromDateOnly"} unwrap
                        &&SymbolEqualityComparer.Default.Equals(unwrap.ContainingType,method.ContainingType)){
                        // date を C# の式の型に展開して戻すだけなら、SQL 列の型と NULL 許容性をそのまま保つ。
                        return this.Expression(originalDate.Expression);
                    }
                    // 文字から date への変換。4番目の引数があるのは datetime と smalldatetime だけ。
                    if(method.Name=="ToDate"&&dateTime.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var textSession,var dateCharacters,var textStyle]} parsedDate
                        &&this.Symbol(parsedDate) is IMethodSymbol{Name:"StringToDateTime"} parse
                        &&parse.ContainingType.ToDisplayString()==Functions+"ConversionFunctions"
                        &&this.Symbol(textSession.Expression) is IPropertySymbol{Name:"Default"} textSettings
                        &&textSettings.ContainingType.ToDisplayString()==Functions+"SqlSession"
                        &&Integer(textStyle.Expression) is{} textFormat&&textFormat is 0 or 101 or 112 or 126){
                        return new NativeSqlConversion("date",this.Expression(dateCharacters.Expression),textFormat==0?null:textFormat);
                    }
                    return new NativeSqlConversion("date",this.Expression(dateTime.Expression));
                case Functions+"SqlTemporal" when method.Name=="ToDateTime"&&args is [var date]:
                    if(date.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var session,var formatted,var style,..]} stringDate
                        &&this.Symbol(stringDate) is IMethodSymbol convert&&convert.Name=="StringToDateTime"
                        &&convert.ContainingType.ToDisplayString()==Functions+"ConversionFunctions"
                        &&this.Symbol(session.Expression) is IPropertySymbol{Name:"Default"} sessionProperty
                        &&sessionProperty.ContainingType.ToDisplayString()==Functions+"SqlSession"
                        &&this.Model(formatted.Expression).GetConstantValue(formatted.Expression,cancellationToken).Value is string digits
                        &&digits.Length==8&&digits.All(char.IsAsciiDigit)&&Integer(style.Expression) is 0 or 112){
                        return new NativeSqlConversion("datetime",new NativeConstantExpression(digits),112);
                    }
                    if(date.Expression is InvocationExpressionSyntax{ArgumentList.Arguments:[var dateSettings,var inputText,var inputStyle,..]} coerce
                        &&this.Symbol(coerce) is IMethodSymbol{Name:"StringToDateTime"} toDate
                        &&toDate.ContainingType.ToDisplayString()==Functions+"ConversionFunctions"
                        &&this.Symbol(dateSettings.Expression) is IPropertySymbol{Name:"Default"} defaultSettings
                        &&defaultSettings.ContainingType.ToDisplayString()==Functions+"SqlSession"
                        &&Integer(inputStyle.Expression) is{} dateFormat&&dateFormat is 0 or 101 or 112 or 126){
                        return new NativeSqlConversion("datetime",this.Expression(inputText.Expression),dateFormat);
                    }
                    return new NativeSqlConversion("datetime",this.Expression(date.Expression));
                case Functions+"DateAndTimeFunctions" when method.Name is "Year" or "Month" or "Day"&&args is [var dateValue]:
                    return new NativeSqlOperator(method.Name,[this.Expression(dateValue.Expression)]);
                case Functions+"DateAndTimeFunctions" when method.Name=="GetDate"&&args is [var dateSession]
                    &&this.Symbol(dateSession.Expression) is IPropertySymbol{Name:"Default"} defaultSession
                    &&defaultSession.ContainingType.ToDisplayString()==Functions+"SqlSession":
                    return new NativeSqlOperator("GetDate",[]);
                case Functions+"DateAndTimeFunctions" when method.Name=="DateDiff"&&args is [var dateUnit,var startDate,var endDate]
                    &&this.Symbol(dateUnit.Expression) is IFieldSymbol{Name:"Year"} yearUnit
                    &&yearUnit.ContainingType.ToDisplayString()==Functions+"SqlDatePart"
                    &&UnwrapNullable(method.Parameters[1].Type).SpecialType==SpecialType.System_DateTime:
                    return new NativeSqlOperator("DateDiffYear",[this.Expression(startDate.Expression),this.Expression(endDate.Expression)]);
                case Functions+"DateAndTimeFunctions" when method.Name=="DateAdd"&&args is [var addUnit,var amount,var addDate]
                    &&this.Symbol(addUnit.Expression) is IFieldSymbol addPart&&addPart.Name is "Millisecond" or "Month"
                    &&addPart.ContainingType.ToDisplayString()==Functions+"SqlDatePart"
                    &&UnwrapNullable(method.Parameters[2].Type).SpecialType==SpecialType.System_DateTime:
                    return new NativeSqlOperator("DateAdd"+addPart.Name,[this.Expression(amount.Expression),this.Expression(addDate.Expression)]);
                case Functions+"DateAndTimeFunctions" when method.Name is "DateName" or "DatePart"&&args is [var options,var datePart,var eventDate]:
                    if(this.Symbol(options.Expression) is IPropertySymbol{Name:"Default"} setting&&setting.ContainingType.ToDisplayString()==Functions+"SqlSession"
                        &&this.Symbol(datePart.Expression) is IFieldSymbol part&&part.ContainingType.ToDisplayString()==Functions+"SqlDatePart"
                        &&part.Name is "Year" or "Month" or "Day" or "IsoWeek"){
                        return new NativeSqlOperator(method.Name+part.Name,[this.Expression(eventDate.Expression)]);
                    }
                    break;
            }
            return null;

            int? Integer(ExpressionSyntax value)=>this.Model(value).GetConstantValue(value,cancellationToken).Value switch{
                int number=>number,byte number=>number,short number=>number,long number when number is >=int.MinValue and <=int.MaxValue=>(int)number,_=>null
            };
            long? IntegerLimit(ExpressionSyntax value)=>this.Model(value).GetConstantValue(value,cancellationToken).Value switch{
                long number=>number,int number=>number,short number=>number,byte number=>number,_=>null
            };
        }

        private static string? MoneyStorage(ITypeSymbol type)=>UnwrapNullable(type).ToDisplayString() switch{
            "Seamless.Database.SqlServer.Types.Money"=>"money",
            "Seamless.Database.SqlServer.Types.SmallMoney"=>"smallmoney",
            _=>null
        };

        private static ITypeSymbol UnwrapNullable(ITypeSymbol type)=>
            type is INamedTypeSymbol named&&named.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T?named.TypeArguments[0]:type;

        private bool TryColumnPath(ExpressionSyntax expression,out string name,out ISymbol? row){
            name="";
            row=null;
            if(expression is MemberAccessExpressionSyntax member&&this.Symbol(member) is{} symbol){
                var prefix=member.Expression;
                if(this.Symbol(prefix) is{} root&&(root is IParameterSymbol||this.groupRows.ContainsValue(root))){
                    name=this.ColumnName(symbol);
                    row=root;
                    return symbol is IPropertySymbol or IFieldSymbol;
                }
                if(this.nullableJoinRow is not null&&prefix is MemberAccessExpressionSyntax nullableValue
                    &&this.Symbol(prefix) is IPropertySymbol{Name:"Value",ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}
                    &&SymbolEqualityComparer.Default.Equals(this.Symbol(nullableValue.Expression),this.nullableJoinRow)){
                    name=this.ColumnName(symbol);
                    row=this.nullableJoinRow;
                    return symbol is IPropertySymbol or IFieldSymbol;
                }
                if(this.Symbol(prefix) is IFieldSymbol{ContainingType.IsTupleType:true}&&this.TryColumnPath(prefix,out var path,out row)){
                    name=path+"."+this.ColumnName(symbol);
                    return symbol is IPropertySymbol or IFieldSymbol;
                }
            }
            if(expression is ConditionalAccessExpressionSyntax{
                Expression:MemberAccessExpressionSyntax receiver,WhenNotNull:MemberBindingExpressionSyntax access}
                &&this.Symbol(receiver) is IFieldSymbol{ContainingType.IsTupleType:true}
                &&this.Symbol(access) is{} column&&this.TryColumnPath(receiver,out var tuple,out row)){
                name=tuple+"."+this.ColumnName(column);
                return column is IPropertySymbol or IFieldSymbol;
            }
            return false;
        }

        private NativeExpression? BindGroupedAggregate(InvocationExpressionSyntax call){
            if(this.Symbol(call) is not IMethodSymbol method){return null;}
            var arguments=call.ArgumentList.Arguments;
            var owner=method.ContainingType.ToDisplayString();
            if(owner=="System.Linq.Enumerable"&&method.Name is "Count" or "LongCount"&&arguments is [var rows]
                &&this.IsGroup(rows.Expression)){
                return new NativeGroupedAggregate(method.Name=="LongCount"?"COUNT_BIG":"COUNT",null,false);
            }
            if(owner!="Seamless.Database.SqlServer.Functions.AggregateFunctions"||method.Name is not ("Count" or "Sum" or "Avg" or "Min" or "Max")
                ||arguments.Count!=1&&(method.Name!="Avg"||arguments.Count!=2
                    ||this.Model(arguments[1].Expression).GetConstantValue(arguments[1].Expression,cancellationToken).Value is not byte)){return null;}
            var source=arguments[0].Expression;
            var distinct=source is InvocationExpressionSyntax{ArgumentList.Arguments:[var distinctRows]} unique
                &&this.Symbol(unique) is IMethodSymbol{IsStatic:true,Name:"Distinct"} distinctMethod
                &&distinctMethod.ContainingType.ToDisplayString()=="System.Linq.Enumerable";
            if(distinct){source=((InvocationExpressionSyntax)source).ArgumentList.Arguments[0].Expression;}
            if(source is not InvocationExpressionSyntax{ArgumentList.Arguments:[var data,{Expression:LambdaExpressionSyntax values}]} select
                ||this.Symbol(select) is not IMethodSymbol{IsStatic:true,Name:"Select"} selected
                ||selected.ContainingType.ToDisplayString()!="System.Linq.Enumerable"){
                return null;
            }
            if(this.IsGroup(data.Expression)){
                return new NativeGroupedAggregate(method.Name.ToUpperInvariant(),values.ExpressionBody is{} body?this.WithRow(values,()=>this.AggregateOperand(body)):this.Lambda(values),distinct);
            }
            var returnType=UnwrapNullable(method.ReturnType).SpecialType;
            var isIntegerSum=method.Name=="Sum"&&!distinct&&returnType is SpecialType.System_Int32 or SpecialType.System_Int64;
            if(isIntegerSum||method.Name is "Min" or "Max"&&method.TypeArguments is [var elementType]
                &&elementType.SpecialType is SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_Int32
                    or SpecialType.System_Int64 or SpecialType.System_Decimal or SpecialType.System_Single or SpecialType.System_Double){
                // 数値の MIN/MAX では重複の除去は結果に影響しない。
                var projected=this.SqlSubquerySource(source);
                if(projected.Stages.LastOrDefault() is not NativeSelect{Columns:[var column]}){
                    throw new Unsupported("NATIVE_SQL_SUBQUERY","集約の入力は1列である必要があります。",select);
                }
                if(column.Expression is NativeConstantExpression{Value:null}){
                    // C# の定数評価で型付き NULL が NULL だけになっても、SQL の集約には入力型が必要になる。
                    var sqlType=(isIntegerSum?returnType:method.TypeArguments[0].SpecialType) switch{
                        SpecialType.System_Byte=>"tinyint",SpecialType.System_Int16=>"smallint",SpecialType.System_Int32=>"int",
                        SpecialType.System_Int64=>"bigint",SpecialType.System_Single=>"real",SpecialType.System_Double=>"float",
                        _=>"decimal(28,0)"
                    };
                    var typedNull=column with{Expression=new NativeSqlConversion(sqlType,column.Expression)};
                    projected=projected with{Stages=projected.Stages.SetItem(projected.Stages.Length-1,new NativeSelect([typedNull]))};
                }
                var operation="Sql"+method.Name;
                return new NativeScalarQuery(projected with{Stages=projected.Stages.Add(new NativeAggregate(operation,new NativeColumnExpression(column.Name)))});
            }
            if(method.Name!="Avg"||distinct||data.Expression is not MemberAccessExpressionSyntax
                ||this.Lambda(values) is not NativeColumnExpression operand){return null;}
            var query=this.Query(data.Expression);
            return new NativeScalarQuery(query with{Stages=query.Stages.Add(new NativeAggregate("SqlAvg",operand))});
        }

        private string ColumnName(ISymbol symbol)=>this.columns.GetValueOrDefault(symbol)??DatabaseSqlNames.Of(symbol);

        private NativeExpression? BindSqlComparison(InvocationExpressionSyntax call){
            const string owner="Seamless.Database.SqlServer.Functions.SqlCompare";
            if(this.Symbol(call) is not IMethodSymbol method||method.ContainingType.ToDisplayString()!=owner
                ||call.ArgumentList.Arguments is not [{Expression:InvocationExpressionSyntax compare}]
                ||this.Symbol(compare) is not IMethodSymbol comparison||comparison.Name!="Compare"
                ||comparison.ContainingType.ToDisplayString() is not (owner or "Seamless.Database.SqlServer.Functions.SqlHierarchyFunctions")){
                return null;
            }
            var operation=method.Name switch{
                "Equal"=>"=","NotEqual"=>"<>","Less"=>"<","LessOrEqual"=>"<=","Greater"=>">","GreaterOrEqual"=>">=",_=>null
            };
            var arguments=compare.ArgumentList.Arguments;
            if(operation is null||arguments.Count is <2 or >3){return null;}
            if(comparison.ContainingType.ToDisplayString()!=owner&&arguments.Count!=2){return null;}
            string? collation=null;
            if(arguments.Count==3){
                if(arguments[2].Expression is not InvocationExpressionSyntax{ArgumentList.Arguments:[var argument]} lookup
                    ||this.Symbol(lookup) is not IMethodSymbol get||get.Name!="Get"||get.ContainingType.Name!="SqlCollation"
                    ||this.Model(argument.Expression).GetConstantValue(argument.Expression,cancellationToken).Value is not string name){return null;}
                collation=name;
            }
            return new NativeBinaryExpression(operation,this.Expression(arguments[0].Expression),this.Expression(arguments[1].Expression)){
                SqlCollation=collation,UsesSqlNullSemantics=true
            };
        }
    }
}
