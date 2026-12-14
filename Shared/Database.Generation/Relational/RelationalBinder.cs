using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
namespace Shared.Database.Generation;

/// <summary>
/// `.rel` の構文木に名前と型を結びつけ、論理プランを作る(言語仕様6章・7.2・8章・10章)。
/// 1つの DB に属する `.rel` を全部まとめて受け取り、1つの名前の範囲として扱う(言語仕様6.8)。
/// 1つの定義の中で誤りを見つけたら、その定義の束縛をやめて次の定義へ進む。誤りのある定義を使う定義は、重ねて診断を出さずに束縛をやめる。
/// </summary>
internal sealed class RelationalBinder{
    private readonly RelationalCatalog catalog;
    private string? completionPath;
    private int completionPosition;
    private readonly List<(string Name,string Detail,string Kind)> completionItems=[];
    internal static (string Name,string Detail,string Kind)[] Complete(RelationalCatalog catalog,
        IEnumerable<RelationalSourceFile> files,string path,int position){
        var binder=new RelationalBinder(catalog){completionPath=path,completionPosition=position};
        binder.CollectDefinitions(files.ToList());
        var owner=binder.order.FirstOrDefault(item=>item.File.Path==path&&item.Syntax.Span.Start<=position&&position<item.Syntax.Span.End);
        if(owner is not null){binder.BindDefinition(owner);}
        return binder.completionItems.ToArray();
    }
    private bool AtCompletion(Scope scope,RelationalSpan span)=>scope.Owner.File.Path==this.completionPath&&span.Start==this.completionPosition;
    private void CompleteExpression(Scope scope,RelationalSpan span,RelationalHeading heading,bool parametersOnly=false,bool columnsOnly=false,string? qualifier=null){
        if(!this.AtCompletion(scope,span)){return;}
        if(qualifier is not null){
            if(heading.Inputs.TryGetValue(qualifier,out var visible)){
                this.completionItems.AddRange(heading.Columns.Where(column=>visible.Contains(column.Name)).Select(column=>(column.Name,column.Type.ToString(),"Column")));
            }
            throw new BindError(null);
        }
        if(!columnsOnly){
            this.completionItems.AddRange(scope.Parameters.Values.Select(parameter=>((parametersOnly?"@":"")+parameter.Name,parameter.Type.ToString(),"Parameter")));
        }
        if(!parametersOnly){
            foreach(var column in heading.Columns){
                if(columnsOnly||!scope.Parameters.ContainsKey(column.Name)){
                    this.completionItems.Add((column.Name,column.Type.ToString(),"Column"));
                }else{
                    foreach(var input in heading.Inputs.OrderBy(pair=>pair.Key,StringComparer.Ordinal)){
                        if(input.Value.Contains(column.Name)){this.completionItems.Add((input.Key+"."+column.Name,column.Type.ToString(),"Column"));}
                    }
                }
            }
        }
        if(!columnsOnly&&!parametersOnly){
            foreach(var input in heading.Inputs.OrderBy(pair=>pair.Key,StringComparer.Ordinal)){
                if(input.Value.Count>0){this.completionItems.Add((input.Key+".","","Relation"));}
            }
            this.completionItems.AddRange(this.order.Where(item=>item!=scope.Owner&&item.Syntax.Body.Source is RelationalScalarBody)
                .Select(item=>(item.Schema==scope.Owner.Schema?item.Name:item.QualifiedName,"","Function")));
            this.completionItems.AddRange(new[]{("true","","Keyword"),("false","","Keyword"),("null","","Keyword")});
        }
        throw new BindError(null);
    }
    private readonly Dictionary<string,RelationalCatalogObject>catalogObjects=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Definition>definitions=new(StringComparer.Ordinal);
    private readonly List<Definition>order=[];
    private readonly List<RelationalDiagnostic>diagnostics=[];

    private RelationalBinder(RelationalCatalog catalog){
        this.catalog=catalog;
        foreach(var item in catalog.Objects){
            if(!this.catalogObjects.ContainsKey(item.QualifiedName)){
                this.catalogObjects.Add(item.QualifiedName,item);
            }
        }
    }

    /// <summary>1つの DB の `.rel` を束縛する。診断はファイルの順、位置の順。</summary>
    public static RelationalBindResult Bind(RelationalCatalog catalog,IEnumerable<RelationalSourceFile>files){
        var binder=new RelationalBinder(catalog);
        var fileList=files.ToList();
        binder.CollectDefinitions(fileList);
        foreach(var definition in binder.order){
            binder.BindDefinition(definition);
        }
        var declarations=binder.order.Where(definition=>definition.Result is not null).Select(definition=>definition.Result!).ToImmutableArray();
        var fileOrder=new Dictionary<string,int>(StringComparer.Ordinal);
        for(var i=0;i<fileList.Count;i++){
            if(!fileOrder.ContainsKey(fileList[i].Path)){
                fileOrder.Add(fileList[i].Path,i);
            }
        }
        var sorted=binder.diagnostics.OrderBy(diagnostic=>fileOrder[diagnostic.Path!]).ThenBy(diagnostic=>diagnostic.Span.Start).ToImmutableArray();
        return new RelationalBindResult(declarations,sorted);
    }

    private void CollectDefinitions(List<RelationalSourceFile>files){
        foreach(var file in files){
            foreach(var declaration in file.File.Declarations){
                var parts=declaration.Name.Parts;
                var name=parts[parts.Length-1].Name;
                var schema=declaration.Schema?.Text??file.Schema;
                if(parts.Length>1){
                    var written=string.Join(".",parts.Take(parts.Length-1).Select(part=>part.Name));
                    if(!string.Equals(written,schema??"",StringComparison.Ordinal)){
                        this.Report(file.Path,declaration.Name.Span,"REL0001","定義の名前に書いたスキーマ `"+written+"` が、所属するスキーマ `"+(schema??"(無し)")+"` と違う");
                        continue;
                    }
                }
                var key=RelationalCatalog.Qualify(schema,name);
                if(this.definitions.ContainsKey(key)){
                    this.Report(file.Path,declaration.Name.Span,"REL0104","定義 `"+key+"` が重なっている(同じ名前で引数の違う関数も書けない)");
                    continue;
                }
                if(this.catalogObjects.TryGetValue(key,out var existing)){
                    this.Report(file.Path,declaration.Name.Span,"REL0104","`"+key+"` は DB の"+KindLabel(existing.Kind)+"と同じ名前");
                    continue;
                }
                var definition=new Definition(file,declaration,schema,name);
                this.definitions.Add(key,definition);
                this.order.Add(definition);
            }
        }
    }

    private void BindDefinition(Definition definition){
        if(definition.State!=DefinitionState.Pending){
            return;
        }
        definition.State=DefinitionState.Binding;
        try{
            var syntax=definition.Syntax;
            var scope=new Scope(definition);
            if(syntax.Body.Source is not RelationalScalarBody&&syntax.HasParameterList&&syntax.Parameters.Length==0){
                throw this.Error(scope,syntax.Name.Span,"REL0001","引数の無い定義は `()` を付けずに書く(ビューになる)");
            }
            var parameters=ImmutableArray.CreateBuilder<RelationalBoundParameterDeclaration>();
            foreach(var parameter in syntax.Parameters){
                if(scope.Parameters.ContainsKey(parameter.Name.Name)){
                    throw this.Error(scope,parameter.Name.Span,"REL0104","引数 `"+parameter.Name.Name+"` が重なっている");
                }
                var type=this.ResolveParameterType(scope,parameter.Type);
                var bound=new RelationalBoundParameterDeclaration(parameter.Name.Name,type);
                scope.Parameters.Add(bound.Name,bound);
                parameters.Add(bound);
            }
            definition.Parameters=parameters.ToImmutable();
            RelationalPlan plan;
            if(syntax.Body.Source is RelationalScalarBody scalar){
                var type=this.ResolveParameterType(scope,scalar.ReturnType);
                var value=this.BindExpression(scalar.Expression,new RelationalHeading([]),scope);
                if(!IsAssignable(value.Type,type)){
                    throw this.Error(scope,value.Span,"REL0201","スカラー演算子の戻り値は `"+type+"`(式は `"+value.Type+"`)");
                }
                plan=new RelationalScalarPlan(type,value,scalar.Span);
            }else if(syntax.IsRecursive){
                plan=this.BindRecursive(scope);
            }else{
                plan=this.BindPipeline(syntax.Body,scope);
            }
            // 定義の名前は C# の行型の名前になり、列はそのメンバーになる。C# は型と同じ名前のメンバーを持てない(CS0542)ので、
            // 定義と同じ名前の列は止める(2026-12-07 利用者の決定。黙って行型の名前を変えない)。
            if(plan.Heading.IndexOf(definition.Name)>=0){
                throw this.Error(scope,syntax.Name.Span,"REL0104","列 `"+definition.Name+"` が定義の名前と重なっている(C# の行型に同じ名前のメンバーを置けない)。定義か列の名前を変える");
            }
            definition.Result=new RelationalBoundDeclaration(definition.File.Path,definition.Schema,definition.Name,syntax.HasParameterList,definition.Parameters,plan,syntax.Span);
            definition.State=DefinitionState.Bound;
        }catch(BindError error){
            if(error.Diagnostic is not null){
                this.diagnostics.Add(error.Diagnostic);
            }
            definition.State=DefinitionState.Failed;
        }
    }

    private RelationalType ResolveParameterType(Scope scope,RelationalName typeName){
        if(typeName.Parts.Length==1&&RelationalType.TryGetKeyword(typeName.Text,out var keyword)){
            return keyword;
        }
        var resolved=this.catalog.ResolveType(typeName.Text);
        if(resolved is null){
            throw this.Error(scope,typeName.Span,"REL0105","型 `"+typeName.Text+"` が見つからない");
        }
        return resolved;
    }

    private RelationalPlan BindRecursive(Scope scope){
        var syntax=scope.Owner.Syntax;
        if(syntax.HasParameterList){
            throw this.Error(scope,syntax.Name.Span,"REL0401","引数のある定義には `rec` を付けられない");
        }
        var body=syntax.Body;
        if(body.Steps.Length==0||body.Steps[body.Steps.Length-1]is not RelationalSetOperation{Operator:RelationalSetOperator.Union}last){
            if(scope.Owner.File.Path==this.completionPath){
                scope.Mode=RecursionMode.Base;
                return this.BindPipeline(body,scope);
            }
            throw this.Error(scope,body.Span,"REL0401","`rec` の定義は、基底の後に `union` と再帰項を書く");
        }
        var references=new List<(RelationalReference Reference,bool Negative)>();
        this.CollectSelfReferences(scope,last.Right,false,references);
        scope.CanCompleteSelf=references.Count==0&&scope.CompletionReferenceIsNegative==false;
        if(references.Count==0&&scope.CompletionReferenceIsNegative is null){
            throw this.Error(scope,last.Span,"REL0401","再帰項(`union` の右側)に自分の名前 `"+scope.Owner.Name+"` が無い");
        }
        if(references.Count>1){
            throw this.Error(scope,references[1].Reference.Span,"REL0401","自分の名前は再帰項の中に1か所だけ書く");
        }
        if(references.Count>0&&references[0].Negative){
            throw this.Error(scope,references[0].Reference.Span,"REL0401","自分の名前を `except`・`not matching`・`divide` の右側や `group` の入力に置けない(単調でない)");
        }
        if(syntax.RecursionLimit is null&&ContainsNewValue(last.Right)){
            throw this.Error(scope,last.Span,"REL0401","再帰項で新しい値を作る式(算術・文字列の連結)を列に入れるときは、`rec(数)` と回数の上限を書く");
        }
        var basePipeline=new RelationalPipeline(body.Source,body.Steps.RemoveAt(body.Steps.Length-1),body.Span);
        scope.Mode=RecursionMode.Base;
        var basePlan=this.BindPipeline(basePipeline,scope);
        scope.Mode=RecursionMode.Step;
        scope.RecursiveHeading=basePlan.Heading;
        var stepPlan=this.BindPipeline(last.Right,scope);
        scope.Mode=RecursionMode.None;
        if(!basePlan.Heading.SameSetAs(stepPlan.Heading)){
            throw this.Error(scope,last.Span,"REL0303","`union` の左右の見出しが合わない(左：`"+basePlan.Heading+"`／右：`"+stepPlan.Heading+"`)");
        }
        stepPlan=Reorder(stepPlan,basePlan.Heading,last.Span);
        return new RelationalRecursivePlan(basePlan,stepPlan,syntax.RecursionLimit,body.Span);
    }

    /// <summary>
    /// 再帰項の中で自分の名前を書いた所を集める。<paramref name="negative"/> は単調でない位置
    /// (`except`・`not matching`・`divide` の右側、`group` の入力)の中か。
    /// </summary>
    private void CollectSelfReferences(Scope scope,RelationalPipeline pipeline,bool negative,List<(RelationalReference,bool)>references){
        var lastGroup=-1;
        for(var i=0;i<pipeline.Steps.Length;i++){
            if(pipeline.Steps[i]is RelationalGroup){
                lastGroup=i;
            }
        }
        this.CollectSelfReferences(scope,pipeline.Source,negative||lastGroup>=0,references);
        for(var i=0;i<pipeline.Steps.Length;i++){
            var inGroupInput=negative||i<lastGroup;
            switch(pipeline.Steps[i]){
                case RelationalJoin join:
                    this.CollectSelfReferences(scope,join.Right,inGroupInput,references);
                    break;
                case RelationalMatching matching:
                    this.CollectSelfReferences(scope,matching.Right,inGroupInput||matching.IsNegated,references);
                    break;
                case RelationalSetOperation operation:
                    this.CollectSelfReferences(scope,operation.Right,inGroupInput||operation.Operator==RelationalSetOperator.Except,references);
                    break;
                case RelationalDivide divide:
                    this.CollectSelfReferences(scope,divide.Right,true,references);
                    break;
            }
        }
    }

    private void CollectSelfReferences(Scope scope,RelationalSource source,bool negative,List<(RelationalReference,bool)>references){
        switch(source){
            case RelationalReference reference:
                if(this.AtCompletion(scope,reference.Name.Parts[reference.Name.Parts.Length-1].Span)){
                    scope.CompletionReferenceIsNegative=negative;
                }
                if(this.ResolveDefinition(reference.Name,scope.Owner.Schema)==scope.Owner){
                    references.Add((reference,negative));
                }
                break;
            case RelationalParenthesized parenthesized:
                this.CollectSelfReferences(scope,parenthesized.Inner,negative,references);
                break;
        }
    }

    /// <summary>`project`・`extend` の列に、新しい値を作る式(算術・文字列の連結・符号の反転)があるか。</summary>
    private static bool ContainsNewValue(RelationalPipeline pipeline){
        if(pipeline.Source is RelationalParenthesized parenthesized&&ContainsNewValue(parenthesized.Inner)){
            return true;
        }
        foreach(var step in pipeline.Steps){
            switch(step){
                case RelationalProject project:
                    if(project.Items.Any(item=>item.Expression is not null&&ContainsArithmetic(item.Expression))){
                        return true;
                    }
                    break;
                case RelationalExtend extend:
                    if(extend.Items.Any(item=>ContainsArithmetic(item.Expression))){
                        return true;
                    }
                    break;
                case RelationalJoin join:
                    if(ContainsNewValue(join.Right)){
                        return true;
                    }
                    break;
                case RelationalMatching matching:
                    if(ContainsNewValue(matching.Right)){
                        return true;
                    }
                    break;
                case RelationalSetOperation operation:
                    if(ContainsNewValue(operation.Right)){
                        return true;
                    }
                    break;
                case RelationalDivide divide:
                    if(ContainsNewValue(divide.Right)){
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static bool ContainsArithmetic(RelationalExpression expression){
        switch(expression){
            case RelationalUnary unary:
                return unary.Operator==RelationalUnaryOperator.Negate||ContainsArithmetic(unary.Operand);
            case RelationalBinary binary:
                switch(binary.Operator){
                    case RelationalBinaryOperator.Add:
                    case RelationalBinaryOperator.Subtract:
                    case RelationalBinaryOperator.Multiply:
                    case RelationalBinaryOperator.Divide:
                    case RelationalBinaryOperator.Remainder:
                        return true;
                    default:
                        return ContainsArithmetic(binary.Left)||ContainsArithmetic(binary.Right);
                }
            default:
                return false;
        }
    }

    private RelationalPlan BindPipeline(RelationalPipeline pipeline,Scope scope){
        var plan=this.BindSource(pipeline.Source,scope);
        foreach(var step in pipeline.Steps){
            plan=this.BindStep(plan,step,scope);
        }
        return plan;
    }

    private RelationalPlan BindSource(RelationalSource source,Scope scope){
        var plan=source switch{
            RelationalParenthesized parenthesized=>this.BindPipeline(parenthesized.Inner,scope),
            RelationalReference reference=>this.BindReference(reference,scope),
            _=>throw new InvalidOperationException()
        };
        var name=source.Alias?.Name;
        if(name is null&&source is RelationalReference input){name=input.Name.Parts.Last().Name;}
        return name is null?plan:plan with{Heading=plan.Heading.AsInput(name)};
    }

    private RelationalPlan BindReference(RelationalReference reference,Scope scope){
        if(this.AtCompletion(scope,reference.Name.Parts[reference.Name.Parts.Length-1].Span)){
            this.CompleteRelation(reference,scope);
            throw new BindError(null);
        }
        var target=this.ResolveDefinition(reference.Name,scope.Owner.Schema);
        if(target is not null){
            return this.BindDefinitionReference(reference,target,scope);
        }
        var item=this.ResolveCatalogObject(reference.Name,scope.Owner.Schema);
        if(item is null){
            throw this.Error(scope,reference.Name.Span,"REL0101","`"+reference.Name.Text+"` が見つからない");
        }
        if(item.Kind!=RelationalCatalogKind.Relation){
            throw this.Error(scope,reference.Name.Span,"REL0106","`"+reference.Name.Text+"` は"+KindLabel(item.Kind).TrimEnd()+"。`.rel` が読めるのは Relation・Relation ビュー・Relation 関数だけ");
        }
        if(reference.HasArgumentList){
            throw this.Error(scope,reference.Span,"REL0204","Relation `"+reference.Name.Text+"` に引数は渡せない");
        }
        return new RelationalScanPlan(item,item.Heading,reference.Span);
    }
    private void CompleteRelation(RelationalReference reference,Scope scope){
        var qualifier=reference.Name.Parts.Length>1?string.Join(".",reference.Name.Parts.Take(reference.Name.Parts.Length-1).Select(part=>part.Name)):null;
        string? Insertion(string? schema,string name){
            if(qualifier is not null){return schema==qualifier?name:null;}
            if(schema==scope.Owner.Schema){return name;}
            if(schema is null&&scope.Owner.Schema is{} ownerSchema&&
                (this.definitions.ContainsKey(RelationalCatalog.Qualify(ownerSchema,name))||
                 this.catalogObjects.ContainsKey(RelationalCatalog.Qualify(ownerSchema,name)))){return null;}
            return RelationalCatalog.Qualify(schema,name);
        }
        foreach(var item in this.catalog.Objects.Where(item=>item.Kind==RelationalCatalogKind.Relation)){
            if(Insertion(item.Schema,item.Name) is{} name&&scope.SourceFilter?.Invoke(item.Heading)!=false){
                this.completionItems.Add((name,item.Heading.ToString(),"Relation"));
            }
        }
        foreach(var item in this.order.Where(item=>item.Syntax.Body.Source is not RelationalScalarBody)){
            if(Insertion(item.Schema,item.Name) is not{} name){continue;}
            if(item==scope.Owner){
                if(scope.Mode==RecursionMode.Step&&scope.CanCompleteSelf&&scope.SourceFilter?.Invoke(scope.RecursiveHeading!)!=false){
                    this.completionItems.Add((name,scope.RecursiveHeading!.ToString(),"Relation"));
                }
                continue;
            }
            this.BindDefinition(item);
            if(item.Result is not{} result||scope.SourceFilter?.Invoke(result.Heading)==false){continue;}
            var detail=result.IsFunction?string.Join(", ",result.Parameters.Select(parameter=>parameter.Type+" "+parameter.Name)):result.Heading.ToString();
            this.completionItems.Add((name,detail,result.IsFunction?"Function":"Relation"));
        }
    }

    private RelationalPlan BindDefinitionReference(RelationalReference reference,Definition target,Scope scope){
        if(target==scope.Owner){
            if(!target.Syntax.IsRecursive){
                throw this.Error(scope,reference.Name.Span,"REL0304","定義 `"+target.QualifiedName+"` が自分自身を使っている。再帰にするときは `rec` を付ける");
            }
            if(scope.Mode!=RecursionMode.Step){
                throw this.Error(scope,reference.Name.Span,"REL0401","基底(`union` の前)には自分の名前を書けない");
            }
            if(reference.HasArgumentList){
                throw this.Error(scope,reference.Span,"REL0204","ビュー `"+target.QualifiedName+"` に引数は渡せない");
            }
            return new RelationalRecursiveReferencePlan(scope.RecursiveHeading!,reference.Span);
        }
        if(target.State==DefinitionState.Binding){
            throw this.Error(scope,reference.Name.Span,"REL0304","定義 `"+scope.Owner.QualifiedName+"` と `"+target.QualifiedName+"` が互いに使い合っている。相互再帰は書けない");
        }
        this.BindDefinition(target);
        if(target.State!=DefinitionState.Bound){
            throw new BindError(null);
        }
        var result=target.Result!;
        if(result.Plan is RelationalScalarPlan){
            throw this.Error(scope,reference.Span,"REL0106","`"+target.QualifiedName+"` はスカラー演算子なので、関係として読めない");
        }
        if(!result.IsFunction){
            if(reference.HasArgumentList){
                throw this.Error(scope,reference.Span,"REL0204","ビュー `"+target.QualifiedName+"` に引数は渡せない");
            }
            return new RelationalCallPlan(target.Schema,target.Name,ImmutableArray<RelationalBoundExpression>.Empty,result.Heading,reference.Span);
        }
        if(!reference.HasArgumentList){
            throw this.Error(scope,reference.Span,"REL0204","関数 `"+target.QualifiedName+"` には引数が要る(`"+target.QualifiedName+"(…)`)");
        }
        if(this.completionPath==scope.Owner.File.Path&&reference.Arguments.Length!=result.Parameters.Length&&
            reference.Arguments.FirstOrDefault(argument=>argument.Span.Start<=this.completionPosition&&this.completionPosition<argument.Span.End) is{} incomplete){
            this.BindExpression(incomplete,new RelationalHeading([]),scope);
        }
        if(reference.Arguments.Length!=result.Parameters.Length){
            throw this.Error(scope,reference.Span,"REL0204","関数 `"+target.QualifiedName+"` の引数は"+result.Parameters.Length+"個(書いたのは"+reference.Arguments.Length+"個)");
        }
        var empty=new RelationalHeading(ImmutableArray<RelationalColumn>.Empty);
        var arguments=ImmutableArray.CreateBuilder<RelationalBoundExpression>();
        for(var i=0;i<reference.Arguments.Length;i++){
            var argument=this.BindExpression(reference.Arguments[i],empty,scope);
            var parameter=result.Parameters[i];
            if(!IsAssignable(argument.Type,parameter.Type)){
                throw this.Error(scope,argument.Span,"REL0204","関数 `"+target.QualifiedName+"` の引数 `"+parameter.Name+"` は `"+parameter.Type+"`(書いたのは `"+argument.Type+"`)");
            }
            arguments.Add(argument);
        }
        return new RelationalCallPlan(target.Schema,target.Name,arguments.ToImmutable(),result.Heading,reference.Span);
    }

    private static bool IsAssignable(RelationalType from,RelationalType to){
        if(from==to){
            return true;
        }
        return RelationalType.TryWiden(from,to,out var widened)&&widened==to;
    }

    private RelationalPlan BindStep(RelationalPlan input,RelationalStep step,Scope scope){
        switch(step){
            case RelationalWhere where:{
                var condition=this.BindExpression(where.Condition,input.Heading,scope);
                this.RequireBool(scope,condition,"条件");
                return new RelationalFilterPlan(input,condition,step.Span);
            }
            case RelationalProject project:
                return this.BindProject(input,project,scope);
            case RelationalRename rename:
                return this.BindRename(input,rename,scope);
            case RelationalExtend extend:
                return this.BindExtend(input,extend,scope);
            case RelationalRemove remove:
                return this.BindRemove(input,remove,scope);
            case RelationalJoin join:
                return this.BindJoin(input,join,scope);
            case RelationalMatching matching:
                return this.BindMatching(input,matching,scope);
            case RelationalSetOperation operation:
                return this.BindSetOperation(input,operation,scope);
            case RelationalDivide divide:
                return this.BindDivide(input,divide,scope);
            case RelationalGroup group:
                return this.BindGroup(input,group,scope);
            default:
                throw new InvalidOperationException();
        }
    }

    private RelationalPlan BindProject(RelationalPlan input,RelationalProject project,Scope scope){
        var names=new HashSet<string>(StringComparer.Ordinal);
        var projections=ImmutableArray.CreateBuilder<RelationalProjection>();
        foreach(var item in project.Items){
            if(!names.Add(item.Name.Name)){
                throw this.Error(scope,item.Name.Span,"REL0104","列 `"+item.Name.Name+"` が重なっている");
            }
            RelationalBoundExpression expression;
            if(item.Expression is null){
                expression=this.BindColumn(item.Name.Name,item.Name.Span,input.Heading,scope);
            }else{
                expression=this.BindExpression(item.Expression,input.Heading,scope);
            }
            projections.Add(new RelationalProjection(item.Name.Name,expression));
        }
        return Project(input,projections.ToImmutable(),project.Span,project.Items.Where(item=>item.Expression is null).Select(item=>item.Name.Name));
    }

    private RelationalPlan BindRename(RelationalPlan input,RelationalRename rename,Scope scope){
        var renamed=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var item in rename.Items){
            this.CompleteExpression(scope,item.From.Span,input.Heading,columnsOnly:true);
            if(input.Heading.IndexOf(item.From.Name)<0){
                throw this.ColumnNotFound(scope,item.From.Name,item.From.Span,input.Heading);
            }
            if(renamed.ContainsKey(item.From.Name)){
                throw this.Error(scope,item.From.Span,"REL0104","列 `"+item.From.Name+"` を2回改名している");
            }
            renamed.Add(item.From.Name,item.To.Name);
        }
        var names=new HashSet<string>(StringComparer.Ordinal);
        var columns=ImmutableArray.CreateBuilder<RelationalColumn>();
        foreach(var column in input.Heading.Columns){
            var name=column.Name;
            if(renamed.TryGetValue(column.Name,out var newName)){
                name=newName;
            }
            if(!names.Add(name)){
                var at=rename.Items.FirstOrDefault(item=>item.To.Name==name)?.To.Span??rename.Span;
                throw this.Error(scope,at,"REL0104","改名した後で列 `"+name+"` が重なる");
            }
            columns.Add(new RelationalColumn(name,column.Type));
        }
        var heading=new RelationalHeading(columns.ToImmutable()){
            Inputs=input.Heading.Inputs.ToImmutableDictionary(pair=>pair.Key,pair=>pair.Value.Select(name=>renamed.TryGetValue(name,out var next)?next:name).ToImmutableHashSet())
        };
        return new RelationalRenamePlan(input,heading,rename.Span);
    }

    private RelationalPlan BindExtend(RelationalPlan input,RelationalExtend extend,Scope scope){
        var projections=ImmutableArray.CreateBuilder<RelationalProjection>();
        for(var i=0;i<input.Heading.Columns.Length;i++){
            var column=input.Heading.Columns[i];
            projections.Add(new RelationalProjection(column.Name,new RelationalBoundColumn(column.Name,i,column.Type,extend.Span)));
        }
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in extend.Items){
            if(input.Heading.IndexOf(item.Name.Name)>=0){
                throw this.Error(scope,item.Name.Span,"REL0104","列 `"+item.Name.Name+"` はもう入力にある");
            }
            if(!names.Add(item.Name.Name)){
                throw this.Error(scope,item.Name.Span,"REL0104","列 `"+item.Name.Name+"` が重なっている");
            }
            var expression=this.BindExpression(item.Expression,input.Heading,scope);
            projections.Add(new RelationalProjection(item.Name.Name,expression));
        }
        return Project(input,projections.ToImmutable(),extend.Span);
    }

    private RelationalPlan BindRemove(RelationalPlan input,RelationalRemove remove,Scope scope){
        var removed=new HashSet<string>(StringComparer.Ordinal);
        foreach(var name in remove.Names){
            this.CompleteExpression(scope,name.Span,input.Heading,columnsOnly:true);
            if(input.Heading.IndexOf(name.Name)<0){
                throw this.ColumnNotFound(scope,name.Name,name.Span,input.Heading);
            }
            if(!removed.Add(name.Name)){
                throw this.Error(scope,name.Span,"REL0104","列 `"+name.Name+"` を2回書いている");
            }
        }
        var projections=ImmutableArray.CreateBuilder<RelationalProjection>();
        for(var i=0;i<input.Heading.Columns.Length;i++){
            var column=input.Heading.Columns[i];
            if(!removed.Contains(column.Name)){
                projections.Add(new RelationalProjection(column.Name,new RelationalBoundColumn(column.Name,i,column.Type,remove.Span)));
            }
        }
        if(projections.Count==0){
            throw this.Error(scope,remove.Span,"REL0306","`remove` で列が1つも残らない");
        }
        return Project(input,projections.ToImmutable(),remove.Span);
    }

    private RelationalHeading JoinHeading(RelationalPlan left,RelationalPlan right,ImmutableArray<RelationalColumn> columns,Scope scope){
        var inputs=left.Heading.Inputs;
        foreach(var pair in right.Heading.Inputs){
            if(inputs.ContainsKey(pair.Key)){
                throw this.Error(scope,right.Span,"REL0104","入力名 `"+pair.Key+"` が重なっている。`as` で別々の名前を付ける");
            }
            inputs=inputs.Add(pair.Key,pair.Value);
        }
        return new(columns){Inputs=inputs};
    }
    private RelationalPlan BindJoin(RelationalPlan left,RelationalJoin join,Scope scope){
        var right=this.BindPipeline(join.Right,scope);
        if(join.Condition is null){
            return this.NaturalJoin(left,right,join.Span,join.OperatorSpan,scope,"自然結合");
        }
        var columns=ImmutableArray.CreateBuilder<RelationalColumn>();
        columns.AddRange(left.Heading.Columns);
        foreach(var column in right.Heading.Columns){
            if(left.Heading.IndexOf(column.Name)>=0){
                throw this.Error(scope,join.Right.Span,"REL0302","`join … on` の左右に同じ名前の列 `"+column.Name+"` がある。先に `rename` する");
            }
            columns.Add(column);
        }
        var heading=this.JoinHeading(left,right,columns.ToImmutable(),scope);
        var condition=this.BindExpression(join.Condition,heading,scope);
        this.RequireBool(scope,condition,"結合の条件");
        return new RelationalJoinPlan(left,right,ImmutableArray<(int,int)>.Empty,condition,heading,join.Span);
    }

    private RelationalJoinPlan NaturalJoin(RelationalPlan left,RelationalPlan right,RelationalSpan span,RelationalSpan operatorSpan,Scope scope,string operation){
        var keys=ImmutableArray.CreateBuilder<(int,int)>();
        var columns=ImmutableArray.CreateBuilder<RelationalColumn>();
        var mismatches=new List<string>();
        columns.AddRange(left.Heading.Columns);
        for(var r=0;r<right.Heading.Columns.Length;r++){
            var column=right.Heading.Columns[r];
            var l=left.Heading.IndexOf(column.Name);
            if(l<0){
                columns.Add(column);
                continue;
            }
            var leftType=left.Heading.Columns[l].Type;
            if(leftType!=column.Type){
                mismatches.Add($"`{column.Name}`（左 `{leftType}`、右 `{column.Type}`）");
            }
            keys.Add((l,r));
        }
        if(keys.Count==0){
            throw this.Error(scope,operatorSpan,"REL0301",operation+"できません。左右に同名の列がありません。");
        }
        if(mismatches.Count>0){
            var names=string.Join("、",keys.Select(key=>"`"+left.Heading.Columns[key.Item1].Name+"`"));
            throw this.Error(scope,operatorSpan,"REL0301",operation+"できません。キー候補 "+names+"。型が異なる列 "+string.Join("、",mismatches)+"。");
        }
        return new RelationalJoinPlan(left,right,keys.ToImmutable(),null,this.JoinHeading(left,right,columns.ToImmutable(),scope),span);
    }

    private RelationalPlan BindMatching(RelationalPlan left,RelationalMatching matching,Scope scope){
        var right=this.BindPipeline(matching.Right,scope);
        var operation="半結合";
        if(matching.IsNegated){
            operation="反結合";
        }
        var joined=this.NaturalJoin(left,right,matching.Span,matching.OperatorSpan,scope,operation);
        var projections=ImmutableArray.CreateBuilder<RelationalProjection>();
        for(var i=0;i<left.Heading.Columns.Length;i++){
            var column=left.Heading.Columns[i];
            projections.Add(new RelationalProjection(column.Name,new RelationalBoundColumn(column.Name,i,column.Type,matching.Span)));
        }
        var matched=new RelationalProjectPlan(joined,projections.ToImmutable(),left.Heading,matching.Span);
        if(!matching.IsNegated){
            return matched;
        }
        return new RelationalSetPlan(RelationalSetOperator.Except,left,matched,Identity(left.Heading.Columns.Length),matching.Span);
    }

    private RelationalPlan BindSetOperation(RelationalPlan left,RelationalSetOperation operation,Scope scope){
        var right=this.BindRight(operation.Right,scope,heading=>operation.Right.Steps.Length>0||left.Heading.SameSetAs(heading));
        if(!left.Heading.SameSetAs(right.Heading)){
            throw this.Error(scope,operation.Span,"REL0303","`"+operation.Operator.ToString().ToLowerInvariant()+"` の左右の見出しが合わない(左：`"+left.Heading+"`／右：`"+right.Heading+"`)");
        }
        var order=left.Heading.Columns.Select(column=>right.Heading.IndexOf(column.Name)).ToImmutableArray();
        return new RelationalSetPlan(operation.Operator,left,right,order,operation.Span);
    }

    private RelationalPlan BindDivide(RelationalPlan left,RelationalDivide divide,Scope scope){
        var right=this.BindRight(divide.Right,scope,heading=>divide.Right.Steps.Length>0||heading.Columns.All(column=>
            left.Heading.IndexOf(column.Name) is var index&&index>=0&&left.Heading.Columns[index].Type==column.Type));
        foreach(var column in right.Heading.Columns){
            var index=left.Heading.IndexOf(column.Name);
            if(index<0){
                throw this.Error(scope,divide.Span,"REL0305","`divide` の右の列 `"+column.Name+"` が左に無い");
            }
            if(left.Heading.Columns[index].Type!=column.Type){
                throw this.Error(scope,divide.Span,"REL0305","`divide` の列 `"+column.Name+"` の型が違う(左 `"+left.Heading.Columns[index].Type+"`、右 `"+column.Type+"`)");
            }
        }
        var remaining=left.Heading.Columns.Where(column=>right.Heading.IndexOf(column.Name)<0).ToImmutableArray();
        if(remaining.Length==0){
            throw this.Error(scope,divide.Span,"REL0305","`divide` で列が1つも残らない");
        }
        return new RelationalDividePlan(left,right,left.Heading.SelectColumns(remaining,remaining.Select(column=>column.Name)),divide.Span);
    }

    private RelationalPlan BindGroup(RelationalPlan input,RelationalGroup group,Scope scope){
        var names=new HashSet<string>(StringComparer.Ordinal);
        var keys=ImmutableArray.CreateBuilder<int>();
        var columns=ImmutableArray.CreateBuilder<RelationalColumn>();
        foreach(var key in group.Keys){
            this.CompleteExpression(scope,key.Span,input.Heading,columnsOnly:true);
            var index=input.Heading.IndexOf(key.Name);
            if(index<0){
                throw this.ColumnNotFound(scope,key.Name,key.Span,input.Heading);
            }
            if(!names.Add(key.Name)){
                throw this.Error(scope,key.Span,"REL0104","キーの列 `"+key.Name+"` が重なっている");
            }
            keys.Add(index);
            columns.Add(input.Heading.Columns[index]);
        }
        var aggregates=ImmutableArray.CreateBuilder<RelationalBoundAggregate>();
        foreach(var aggregate in group.Aggregates){
            if(!names.Add(aggregate.Name.Name)){
                throw this.Error(scope,aggregate.Name.Span,"REL0104","列 `"+aggregate.Name.Name+"` が重なっている");
            }
            var bound=this.BindAggregate(aggregate,input.Heading,scope);
            aggregates.Add(bound);
            columns.Add(new RelationalColumn(bound.Name,bound.Type));
        }
        return new RelationalGroupPlan(input,keys.ToImmutable(),aggregates.ToImmutable(),input.Heading.SelectColumns(columns.ToImmutable(),group.Keys.Select(key=>key.Name)),group.Span);
    }

    private RelationalBoundAggregate BindAggregate(RelationalAggregate aggregate,RelationalHeading heading,Scope scope){
        if(aggregate.Function==RelationalAggregateFunction.Count){
            return new RelationalBoundAggregate(aggregate.Name.Name,aggregate.Function,null,RelationalType.Long);
        }
        var argument=this.BindExpression(aggregate.Argument!,heading,scope);
        var name=aggregate.Function.ToString().ToLowerInvariant();
        switch(aggregate.Function){
            case RelationalAggregateFunction.Sum:
                if(!argument.Type.IsNumeric){
                    throw this.Error(scope,argument.Span,"REL0203","`sum` の引数は数値(型は `"+argument.Type+"`)");
                }
                return new RelationalBoundAggregate(aggregate.Name.Name,aggregate.Function,argument,argument.Type);
            case RelationalAggregateFunction.Avg:
                if(!argument.Type.IsNumeric){
                    throw this.Error(scope,argument.Span,"REL0203","`avg` の引数は数値(型は `"+argument.Type+"`)");
                }
                var type=RelationalType.Double;
                if(argument.Type==RelationalType.Decimal){
                    type=RelationalType.Decimal;
                }
                return new RelationalBoundAggregate(aggregate.Name.Name,aggregate.Function,argument,type);
            default:
                if(!argument.Type.IsOrdered){
                    throw this.Error(scope,argument.Span,"REL0203","`"+name+"` の引数は順序のある型(型は `"+argument.Type+"`)");
                }
                return new RelationalBoundAggregate(aggregate.Name.Name,aggregate.Function,argument,argument.Type);
        }
    }

    private RelationalBoundExpression BindExpression(RelationalExpression expression,RelationalHeading heading,Scope scope){
        switch(expression){
            case RelationalLiteral literal:
                return BindLiteral(literal);
            case RelationalColumnReference column:
                this.CompleteExpression(scope,column.NameSpan,heading,qualifier:column.Qualifier?.Name);
                if(column.Qualifier is{} qualifier){
                    if(!heading.Inputs.TryGetValue(qualifier.Name,out var visible)||!visible.Contains(column.Name)){
                        throw this.Error(scope,column.Span,"REL0102","列 `"+qualifier.Name+"."+column.Name+"` はこの段の入力にない");
                    }
                }else if(scope.Parameters.TryGetValue(column.Name,out var argument)){
                    return new RelationalBoundParameter(column.Name,argument.Type,column.Span);
                }
                return this.BindColumn(column.Name,column.Span,heading,scope);
            case RelationalParameterReference parameter:
                this.CompleteExpression(scope,parameter.Span,heading,parametersOnly:true);
                if(!scope.Parameters.TryGetValue(parameter.Name,out var declaration)){
                    throw this.Error(scope,parameter.Span,"REL0103","引数 `@"+parameter.Name+"` が見つからない");
                }
                return new RelationalBoundParameter(parameter.Name,declaration.Type,parameter.Span);
            case RelationalUnary unary:
                return this.BindUnary(unary,heading,scope);
            case RelationalBinary binary:
                return this.BindBinary(binary,heading,scope);
            case RelationalScalarCall call:
                return this.BindScalarCall(call,heading,scope);
            default:
                throw new InvalidOperationException();
        }
    }

    private RelationalBoundExpression BindScalarCall(RelationalScalarCall call,RelationalHeading heading,Scope scope){
        if(this.AtCompletion(scope,call.Name.Parts[call.Name.Parts.Length-1].Span)){
            var qualifier=call.Name.Parts.Length==1?null:string.Join(".",call.Name.Parts.Take(call.Name.Parts.Length-1).Select(part=>part.Name));
            this.completionItems.AddRange(this.order.Where(item=>item!=scope.Owner&&item.Syntax.Body.Source is RelationalScalarBody&&
                (qualifier is null||item.Schema==qualifier)).Select(item=>
                (qualifier is not null||item.Schema==scope.Owner.Schema?item.Name:item.QualifiedName,"","Function")));
            throw new BindError(null);
        }
        var definition=this.ResolveDefinition(call.Name,scope.Owner.Schema);
        if(definition is null&&call.Name.Text=="System.DateTime"){
            if(call.Arguments.Length!=3||call.Arguments[0] is not RelationalLiteral{Value:int year}||
                call.Arguments[1] is not RelationalLiteral{Value:int month}||call.Arguments[2] is not RelationalLiteral{Value:int day}||
                year is <1 or >9999||month is <1 or >12||day<1||day>DateTime.DaysInMonth(year,month)){
                throw this.Error(scope,call.Span,"REL0204","System.DateTime には有効な年・月・日の整数リテラルを指定する");
            }
            return new RelationalBoundLiteral(new DateTime(year,month,day),RelationalType.Ordered("global::System.DateTime"),call.Span);
        }
        if(definition is null||definition.Syntax.Body.Source is not RelationalScalarBody){
            throw this.Error(scope,call.Name.Span,"REL0106","`"+call.Name.Text+"` は `.rel` で定義したスカラー演算子ではない");
        }
        if(definition.State==DefinitionState.Binding){
            throw this.Error(scope,call.Name.Span,"REL0304","スカラー演算子の呼び出しが循環している: `"+definition.QualifiedName+"`");
        }
        this.BindDefinition(definition);
        if(definition.Result is not{Plan:RelationalScalarPlan scalar} bound){throw new BindError(null);}
        if(call.Arguments.Length!=bound.Parameters.Length){
            throw this.Error(scope,call.Span,"REL0204","スカラー演算子 `"+call.Name.Text+"` の引数は"+bound.Parameters.Length+"個");
        }
        var arguments=ImmutableArray.CreateBuilder<RelationalBoundExpression>();
        for(var index=0;index<bound.Parameters.Length;index++){
            var argument=this.BindExpression(call.Arguments[index],heading,scope);
            var parameter=bound.Parameters[index];
            if(!IsAssignable(argument.Type,parameter.Type)){
                throw this.Error(scope,argument.Span,"REL0204","引数 `"+parameter.Name+"` は `"+parameter.Type+"` (式は `"+argument.Type+"`)");
            }
            arguments.Add(argument);
        }
        return new RelationalBoundScalarCall(definition.Schema,definition.Name,arguments.ToImmutable(),scalar.ReturnType,call.Span);
    }

    private static RelationalBoundExpression BindLiteral(RelationalLiteral literal){
        switch(literal.Kind){
            case RelationalTokenKind.IntegerLiteral:
                return new RelationalBoundLiteral(literal.Value!,RelationalType.Int,literal.Span);
            case RelationalTokenKind.LongLiteral:
                return new RelationalBoundLiteral(literal.Value!,RelationalType.Long,literal.Span);
            case RelationalTokenKind.DecimalLiteral:
                return new RelationalBoundLiteral(literal.Value!,RelationalType.Decimal,literal.Span);
            case RelationalTokenKind.DoubleLiteral:
                return new RelationalBoundLiteral(literal.Value!,RelationalType.Double,literal.Span);
            case RelationalTokenKind.StringLiteral:
                return new RelationalBoundLiteral(literal.Value!,RelationalType.String,literal.Span);
            case RelationalTokenKind.True:
                return new RelationalBoundLiteral(true,RelationalType.Bool,literal.Span);
            case RelationalTokenKind.False:
                return new RelationalBoundLiteral(false,RelationalType.Bool,literal.Span);
            default:
                // `null` は構文の段で REL0205 を出してある。
                throw new BindError(null);
        }
    }

    private RelationalBoundColumn BindColumn(string name,RelationalSpan span,RelationalHeading heading,Scope scope){
        this.CompleteExpression(scope,span,heading,columnsOnly:true);
        var index=heading.IndexOf(name);
        if(index<0){
            throw this.ColumnNotFound(scope,name,span,heading);
        }
        return new RelationalBoundColumn(name,index,heading.Columns[index].Type,span);
    }

    private RelationalBoundExpression BindUnary(RelationalUnary unary,RelationalHeading heading,Scope scope){
        var operand=this.BindExpression(unary.Operand,heading,scope);
        if(unary.Operator==RelationalUnaryOperator.Not){
            if(operand.Type!=RelationalType.Bool){
                throw this.Error(scope,unary.Span,"REL0201","`!` は `bool` にだけ使える(型は `"+operand.Type+"`)");
            }
            return new RelationalBoundUnary(unary.Operator,operand,RelationalType.Bool,unary.Span);
        }
        if(!operand.Type.IsNumeric){
            throw this.Error(scope,unary.Span,"REL0201","`-` は数値にだけ使える(型は `"+operand.Type+"`)");
        }
        return new RelationalBoundUnary(unary.Operator,operand,operand.Type,unary.Span);
    }

    private RelationalBoundExpression BindBinary(RelationalBinary binary,RelationalHeading heading,Scope scope){
        var left=this.BindExpression(binary.Left,heading,scope);
        var right=this.BindExpression(binary.Right,heading,scope);
        var symbol=Symbol(binary.Operator);
        if(binary.Operator is >=RelationalBinaryOperator.Equal and <=RelationalBinaryOperator.GreaterOrEqual&&
            left is RelationalBoundParameter a&&right is RelationalBoundParameter b&&a.Name==b.Name){
            throw this.Error(scope,binary.Span,"REL0107","比較の両辺が同じ引数 `"+a.Name+"` を参照している。列を参照するには `入力名.列名` と書く");
        }
        switch(binary.Operator){
            case RelationalBinaryOperator.Or:
            case RelationalBinaryOperator.And:
                if(left.Type!=RelationalType.Bool||right.Type!=RelationalType.Bool){
                    throw this.Mismatch(scope,binary,symbol,left,right,"両辺は `bool`");
                }
                return new RelationalBoundBinary(binary.Operator,left,right,RelationalType.Bool,RelationalType.Bool,binary.Span);
            case RelationalBinaryOperator.Add:
                if(left.Type==RelationalType.String&&right.Type==RelationalType.String){
                    return new RelationalBoundBinary(binary.Operator,left,right,RelationalType.String,RelationalType.String,binary.Span);
                }
                return this.Arithmetic(binary,symbol,left,right,scope);
            case RelationalBinaryOperator.Subtract:
            case RelationalBinaryOperator.Multiply:
            case RelationalBinaryOperator.Divide:
            case RelationalBinaryOperator.Remainder:
                return this.Arithmetic(binary,symbol,left,right,scope);
            case RelationalBinaryOperator.Equal:
            case RelationalBinaryOperator.NotEqual:{
                if(RelationalType.TryWiden(left.Type,right.Type,out var widened)){
                    return new RelationalBoundBinary(binary.Operator,left,right,widened,RelationalType.Bool,binary.Span);
                }
                if(left.Type==right.Type&&!left.Type.IsNumeric){
                    return new RelationalBoundBinary(binary.Operator,left,right,left.Type,RelationalType.Bool,binary.Span);
                }
                throw this.Mismatch(scope,binary,symbol,left,right,"同じ型どうしで比べる");
            }
            default:{
                if(RelationalType.TryWiden(left.Type,right.Type,out var widened)){
                    return new RelationalBoundBinary(binary.Operator,left,right,widened,RelationalType.Bool,binary.Span);
                }
                if(left.Type==right.Type&&left.Type.Category==RelationalTypeCategory.Ordered){
                    return new RelationalBoundBinary(binary.Operator,left,right,left.Type,RelationalType.Bool,binary.Span);
                }
                if(left.Type==RelationalType.String&&right.Type==RelationalType.String){
                    throw this.Error(scope,binary.Span,"REL0201","文字列に大小の比較(`"+symbol+"`)は無い(C# と同じ)");
                }
                throw this.Mismatch(scope,binary,symbol,left,right,"順序のある同じ型どうしで比べる");
            }
        }
    }

    private RelationalBoundExpression Arithmetic(RelationalBinary binary,string symbol,RelationalBoundExpression left,RelationalBoundExpression right,Scope scope){
        if(!RelationalType.TryWiden(left.Type,right.Type,out var widened)){
            if(left.Type.IsNumeric&&right.Type.IsNumeric){
                throw this.Mismatch(scope,binary,symbol,left,right,"`decimal` と `double` は混ぜられない");
            }
            throw this.Mismatch(scope,binary,symbol,left,right,"両辺は数値");
        }
        return new RelationalBoundBinary(binary.Operator,left,right,widened,widened,binary.Span);
    }

    private BindError Mismatch(Scope scope,RelationalBinary binary,string symbol,RelationalBoundExpression left,RelationalBoundExpression right,string rule){
        return this.Error(scope,binary.Span,"REL0201","`"+symbol+"` の両辺の型が合わない(左 `"+left.Type+"`、右 `"+right.Type+"`。"+rule+")");
    }

    private void RequireBool(Scope scope,RelationalBoundExpression expression,string what){
        if(expression.Type!=RelationalType.Bool){
            throw this.Error(scope,expression.Span,"REL0202",what+"が `bool` ではない(型は `"+expression.Type+"`)");
        }
    }

    private static string Symbol(RelationalBinaryOperator op){
        switch(op){
            case RelationalBinaryOperator.Or:
                return "||";
            case RelationalBinaryOperator.And:
                return "&&";
            case RelationalBinaryOperator.Equal:
                return "==";
            case RelationalBinaryOperator.NotEqual:
                return "!=";
            case RelationalBinaryOperator.Less:
                return "<";
            case RelationalBinaryOperator.LessOrEqual:
                return "<=";
            case RelationalBinaryOperator.Greater:
                return ">";
            case RelationalBinaryOperator.GreaterOrEqual:
                return ">=";
            case RelationalBinaryOperator.Add:
                return "+";
            case RelationalBinaryOperator.Subtract:
                return "-";
            case RelationalBinaryOperator.Multiply:
                return "*";
            case RelationalBinaryOperator.Divide:
                return "/";
            default:
                return "%";
        }
    }

    /// <summary>射影を作る。見出しは <paramref name="projections"/> の順。</summary>
    private static RelationalProjectPlan Project(RelationalPlan input,ImmutableArray<RelationalProjection>projections,RelationalSpan span,IEnumerable<string>? retained=null){
        var columns=projections.Select(projection=>new RelationalColumn(projection.Name,projection.Expression.Type)).ToImmutableArray();
        var heading=input.Heading.SelectColumns(columns,retained??columns.Select(column=>column.Name));
        return new RelationalProjectPlan(input,projections,heading,span);
    }

    /// <summary>列の名前の集合が同じ見出しを、<paramref name="heading"/> の並びにそろえる。並びが同じならそのまま返す。</summary>
    private static RelationalPlan Reorder(RelationalPlan plan,RelationalHeading heading,RelationalSpan span){
        var same=true;
        for(var i=0;i<heading.Columns.Length;i++){
            if(plan.Heading.Columns[i].Name!=heading.Columns[i].Name){
                same=false;
            }
        }
        if(same){
            return plan;
        }
        var projections=heading.Columns.Select(column=>{
            var index=plan.Heading.IndexOf(column.Name);
            return new RelationalProjection(column.Name,new RelationalBoundColumn(column.Name,index,column.Type,span));
        }).ToImmutableArray();
        return Project(plan,projections,span);
    }

    private static ImmutableArray<int>Identity(int count)=>Enumerable.Range(0,count).ToImmutableArray();

    /// <summary>
    /// 名前から `.rel` の定義を探す。スキーマを書いた名前はそのスキーマで、書かない名前は今のスキーマ、続いてスキーマの無い場所で探す。
    /// </summary>
    private Definition? ResolveDefinition(RelationalName name,string? currentSchema){
        foreach(var key in CandidateKeys(name,currentSchema)){
            if(this.definitions.TryGetValue(key,out var definition)){
                return definition;
            }
            if(this.catalogObjects.ContainsKey(key)){
                return null;
            }
        }
        return null;
    }

    private RelationalCatalogObject? ResolveCatalogObject(RelationalName name,string? currentSchema){
        foreach(var key in CandidateKeys(name,currentSchema)){
            if(this.catalogObjects.TryGetValue(key,out var item)){
                return item;
            }
            if(this.definitions.ContainsKey(key)){
                return null;
            }
        }
        return null;
    }

    private static IEnumerable<string>CandidateKeys(RelationalName name,string? currentSchema){
        if(name.Parts.Length>1){
            yield return name.Text;
            yield break;
        }
        var single=name.Parts[0].Name;
        if(!string.IsNullOrEmpty(currentSchema)){
            yield return RelationalCatalog.Qualify(currentSchema,single);
        }
        yield return single;
    }

    private static string KindLabel(RelationalCatalogKind kind){
        switch(kind){
            case RelationalCatalogKind.Relation:
                return " Relation ";
            case RelationalCatalogKind.Table:
                return " Table ";
            case RelationalCatalogKind.DirectSet:
                return "取引を通さない表";
            case RelationalCatalogKind.View:
                return "C# のビュー";
            case RelationalCatalogKind.Function:
                return "C# の関数";
            default:
                return "取り込んだ DB の物";
        }
    }

    private BindError ColumnNotFound(Scope scope,string name,RelationalSpan span,RelationalHeading heading){
        var available=string.Join(", ",heading.Columns.Select(column=>column.Name));
        if(available.Length==0){
            return this.Error(scope,span,"REL0102","列 `"+name+"` が見つからない(ここでは列を使えない)");
        }
        return this.Error(scope,span,"REL0102","列 `"+name+"` が見つからない(使える列：`"+available+"`)");
    }

    private BindError Error(Scope scope,RelationalSpan span,string id,string message)=>new(new RelationalDiagnostic(id,message,span,scope.Owner.File.Path));

    private void Report(string path,RelationalSpan span,string id,string message){
        this.diagnostics.Add(new RelationalDiagnostic(id,message,span,path));
    }

    private enum DefinitionState{
        Pending,
        Binding,
        Bound,
        Failed,
    }

    private enum RecursionMode{
        None,
        /// <summary>`rec` の基底を束縛している。自分の名前は書けない。</summary>
        Base,
        /// <summary>`rec` の再帰項を束縛している。自分の名前は前の回で増えた行。</summary>
        Step,
    }

    private sealed class Definition{
        public Definition(RelationalSourceFile file,RelationalDeclaration syntax,string? schema,string name){
            this.File=file;
            this.Syntax=syntax;
            this.Schema=schema;
            this.Name=name;
        }

        public RelationalSourceFile File{get;}

        public RelationalDeclaration Syntax{get;}

        public string? Schema{get;}

        public string Name{get;}

        public string QualifiedName=>RelationalCatalog.Qualify(this.Schema,this.Name);

        public DefinitionState State{get;set;}

        public ImmutableArray<RelationalBoundParameterDeclaration>Parameters{get;set;}=ImmutableArray<RelationalBoundParameterDeclaration>.Empty;

        public RelationalBoundDeclaration? Result{get;set;}
    }

    private sealed class Scope{
        public Scope(Definition owner){
            this.Owner=owner;
        }

        public Definition Owner{get;}

        public Dictionary<string,RelationalBoundParameterDeclaration>Parameters{get;}=new(StringComparer.Ordinal);

        public RecursionMode Mode{get;set;}

        public RelationalHeading? RecursiveHeading{get;set;}
        public Func<RelationalHeading,bool>? SourceFilter{get;set;}
        public bool? CompletionReferenceIsNegative{get;set;}
        public bool CanCompleteSelf{get;set;}
    }
    private RelationalPlan BindRight(RelationalPipeline pipeline,Scope scope,Func<RelationalHeading,bool> filter){
        if(this.completionPath is null){return this.BindPipeline(pipeline,scope);}
        var previous=scope.SourceFilter;
        scope.SourceFilter=filter;
        try{return this.BindPipeline(pipeline,scope);}
        finally{scope.SourceFilter=previous;}
    }

    /// <summary>束縛をやめる。<see cref="Diagnostic"/> が null なら、別の所で診断を出してある。</summary>
    private sealed class BindError:Exception{
        public BindError(RelationalDiagnostic? diagnostic){
            this.Diagnostic=diagnostic;
        }

        public RelationalDiagnostic? Diagnostic{get;}
    }
}
