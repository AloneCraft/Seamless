using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management;

internal sealed record RelationalQueryConversion(string Source,string Kind,string Original,string? RelationalCode,string[] Notes,string? UnsupportedReason);

public static partial class DatabaseDesigner{
    private sealed record JoinInput(string Path,HashSet<string> Columns,string Key,string? Collation,string[] PrimaryKey);
    private sealed record ConvertedQuery(string[] Lines,string[] Notes);
    private sealed record ViewInput(string Path,RelationalTableConversion Table,int Index){
        internal HashSet<string> Columns{get;}=new(Table.KeyColumns,StringComparer.Ordinal);
        internal string Alias(string column)=>"Source"+this.Index.ToString(CultureInfo.InvariantCulture)+"_"+column;
    }
    private sealed record ViewJoin(ViewInput Right,string LeftKey,string RightKey);
    private const string SqlFunctions="Seamless.Database.SqlServer.Functions.";

    internal static (Definition Definition,RelationalQueryConversion[] Queries) ConvertRelationQueries(Definition source,
        CSharpCompilation semantics,RelationalConversionDraft conversion){
        var target=conversion.Definition;
        var tables=conversion.Tables.Where(table=>table.UnsupportedReason is null).ToDictionary(table=>table.Source,StringComparer.Ordinal);
        var schemas=tables.Keys.Select(path=>SplitRelation(path).Schema).Append("").ToHashSet(StringComparer.Ordinal);
        var files=source.Source.Files.Select(file=>file.Path).ToHashSet(StringComparer.Ordinal);
        var queries=QueryMembers(semantics,Container(semantics,source),Schemas(source)).Where(query=>files.Contains(query.Syntax.SyntaxTree.FilePath))
            .OrderBy(query=>query.Path,StringComparer.Ordinal).ToArray();
        var occupied=conversion.Tables.SelectMany(table=>table.Relations).Concat(queries.Select(query=>query.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var projection=conversion.Tables.SingleOrDefault(table=>table.QueryProjection is not null);
        var lines=new List<(string Schema,string[] Definition)>();
        var report=new List<RelationalQueryConversion>();
        foreach(var query in queries){
            var original=query.Syntax.ToString();
            if(tables.ContainsKey(query.Path)||!schemas.Contains(query.Schema)){
                report.Add(new(query.Path,query.Kind,original,null,[],"公開名が表と重なるか、変換先に所属スキーマがありません。"));
                continue;
            }
            var model=semantics.GetSemanticModel(query.Syntax.SyntaxTree);
            var expression=SingleReturnExpression(query.Syntax);
            ConvertedQuery? result=null;
            var reason="戻り値と参照先から純粋な関係式への変換を確認できません。";
            if(expression is not null&&query.Kind=="View"){
                result=ConvertJoinView(query,model,expression,tables);
                if(result is null&&query.Path==EmployeeDepartmentView){
                    result=ConvertNullFilteredJoinView(query,model,expression,tables,projection,occupied);
                }
                if(result is null){reason=UnsupportedViewReason(model,expression);}
            }else if(expression is not null&&query.Kind=="ScalarFunction"){
                result=ConvertDateFunction(query,model,expression);
                reason="常に値を返す対応済みのスカラー式として判定できません。";
            }
            if(result is null){report.Add(new(query.Path,query.Kind,original,null,[],reason));continue;}
            lines.Add((query.Schema,result.Lines));
            report.Add(new(query.Path,query.Kind,original,string.Join("\n",result.Lines),result.Notes,null));
        }
        if(lines.Count==0){return (target,report.ToArray());}
        var text=new StringBuilder("database ").Append(RelPath(target.EntryType)).Append('\n');
        foreach(var group in lines.GroupBy(item=>item.Schema,StringComparer.Ordinal)){
            var indent="    ";
            if(group.Key.Length>0){text.Append(indent).Append("schema ").Append(RelPath(group.Key)).Append('\n');indent+="    ";}
            foreach(var item in group){foreach(var line in item.Definition){text.Append(indent).Append(line).Append('\n');}}
        }
        return (target with{Source=target.Source with{Files=[..target.Source.Files,new(target.Database+".rel",text.ToString())]}},report.ToArray());
    }

    private static ExpressionSyntax? SingleReturnExpression(MemberDeclarationSyntax member)=>member switch{
        PropertyDeclarationSyntax{ExpressionBody:{} body}=>body.Expression,
        MethodDeclarationSyntax{ExpressionBody:{} body}=>body.Expression,
        MethodDeclarationSyntax{Body.Statements:[ReturnStatementSyntax returned]}=>returned.Expression,
        _=>null
    };

    private static string UnsupportedViewReason(SemanticModel model,ExpressionSyntax expression){
        var calls=expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().ToArray();
        var reasons=new List<string>();
        if(calls.Any(call=>IsCall(model,call,"Seamless.Linq.Set","LeftJoinPairs")||
            IsCall(model,call,"Seamless.Linq.Set","LeftJoinPairsWithPrimaryKey"))){
            reasons.Add("左外部結合を一致行と不一致行に分ける変換が未対応です。");
        }
        if(calls.Count(call=>IsCall(model,call,"Seamless.Linq.Set","JoinPairs"))>1){
            reasons.Add("3表以上の等値結合の変換が未対応です。");
        }
        if(expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(test=>NullTestedValue(test) is not null)){
            reasons.Add("NULL 判定を補助リレーションの行の有無に置き換える変換が未対応です。");
        }
        if(reasons.Count>0){return string.Join(" ",reasons);}
        return "現在は、変換済みの2表を等値結合し、主リレーションの列を射影する形のうち、主キーを返していて行が重ならないと分かるものに対応しています。";
    }

    private static ConvertedQuery? ConvertDateFunction(QueryMember query,SemanticModel model,ExpressionSyntax expression){
        if(query.Member is not IMethodSymbol{Parameters.Length:0}||ValueType(query.Result)?.SpecialType!=SpecialType.System_DateTime){return null;}
        while(Unparenthesize(expression) is InvocationExpressionSyntax wrapper&&IsCall(model,wrapper,SqlFunctions+"SqlTemporal","ToDateTime")&&
            wrapper.ArgumentList.Arguments is [var inner]){expression=inner.Expression;}
        if(ProjectionColumn(model,expression) is ObjectCreationExpressionSyntax{Initializer:null,ArgumentList.Arguments:[var yearPart,var monthPart,var dayPart]} created&&
            model.GetTypeInfo(created).Type?.SpecialType==SpecialType.System_DateTime&&
            model.GetConstantValue(yearPart.Expression) is{HasValue:true,Value:int year and >=1753 and <=9999}&&
            model.GetConstantValue(monthPart.Expression) is{HasValue:true,Value:int month and >=1 and <=12}&&
            model.GetConstantValue(dayPart.Expression) is{HasValue:true,Value:int day and >=1}&&day<=DateTime.DaysInMonth(year,month)){
            return FixedDate(new(year,month,day));
        }
        if(Unparenthesize(expression) is not InvocationExpressionSyntax conversion||!IsCall(model,conversion,SqlFunctions+"ConversionFunctions","StringToDateTime")||
            conversion.ArgumentList.Arguments is not [var session,var value,var style]||
            model.GetSymbolInfo(session.Expression).Symbol is not{} member||member.Name!="Default"||member.ContainingType.ToDisplayString()!=SqlFunctions+"SqlSession"||
            model.GetConstantValue(style.Expression) is not{HasValue:true,Value:112}||
            model.GetConstantValue(value.Expression) is not{HasValue:true,Value:string date}||
            !DateTime.TryParseExact(date,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)||parsed<new DateTime(1753,1,1)){return null;}
        return FixedDate(parsed);

        ConvertedQuery FixedDate(DateTime value)=>new(
            [FormattableString.Invariant($"System.DateTime {RelName(query.Member.Name)}() = System.DateTime({value.Year}, {value.Month}, {value.Day})")],
            ["固定の日付を NULL なしのスカラー値として返す"]);
    }

    private static ConvertedQuery? ConvertJoinView(QueryMember query,SemanticModel model,ExpressionSyntax expression,IReadOnlyDictionary<string,RelationalTableConversion> tables){
        if(Unparenthesize(expression) is not InvocationExpressionSyntax project||!IsRowProjection(model,project)||
            project.ArgumentList.Arguments is not [var source,var selector]||Unparenthesize(source.Expression) is not InvocationExpressionSyntax join||
            !IsCall(model,join,"Seamless.Linq.Set","JoinPairs")||join.Expression is not MemberAccessExpressionSyntax joinMember||
            join.ArgumentList.Arguments is not [var rightSource,var leftKey,var rightKey]||
            ReadJoinInput(model,joinMember.Expression,leftKey.Expression,query.Receiver,tables) is not{} left||
            ReadJoinInput(model,rightSource.Expression,rightKey.Expression,query.Receiver,tables) is not{} right||left.Collation!=right.Collation||
            selector.Expression is not SimpleLambdaExpressionSyntax{ExpressionBody:ObjectCreationExpressionSyntax creation} projection||
            model.GetSymbolInfo(creation).Symbol is not IMethodSymbol constructor||!SymbolEqualityComparer.Default.Equals(constructor.ContainingType,query.Result)||
            creation.Initializer is not null||creation.ArgumentList?.Arguments is not{} arguments||arguments.Count!=constructor.Parameters.Length){return null;}
        var leftFields=new List<string>{left.Key};
        var rightFields=new List<string>{right.Key};
        var output=new List<string>();
        var returned=new HashSet<(string Side,string Column)>();
        for(var index=0;index<arguments.Count;index++){
            var argument=arguments[index];
            if(argument.NameColon is not null||ProjectionColumn(model,argument.Expression) is not{} field){return null;}
            var parts=AccessParts(field);
            if(parts is not [var variable,var side,var column]||variable!=projection.Parameter.Identifier.ValueText){return null;}
            if(side=="Item1"&&left.Columns.Contains(column)){if(!leftFields.Contains(column)){leftFields.Add(column);}}
            else if(side=="Item2"&&right.Columns.Contains(column)){if(!rightFields.Contains(column)){rightFields.Add(column);}}
            else{return null;}
            output.Add(RelName(constructor.Parameters[index].Name)+" = "+RelName(side+"_"+column));
            returned.Add((side,column));
        }
        // .rel の結果は集合なので、元のビューの行が重ならないと分かるときだけ変換する。
        // 片方の主キーを全部返し、もう片方も主キーを全部返すか、主キーで1行に決まることを確かめる。
        bool Returns(string side,JoinInput input)=>input.PrimaryKey.Length>0&&input.PrimaryKey.All(key=>returned.Contains((side,key)));
        bool IsLookup(JoinInput input)=>input.PrimaryKey is [var key]&&key==input.Key;
        var leftReturned=Returns("Item1",left);
        var rightReturned=Returns("Item2",right);
        if(!(leftReturned&&(rightReturned||IsLookup(right))||rightReturned&&IsLookup(left))){return null;}
        return new([
            RelName(query.Member.Name)+" =",
            "    "+RelPath(left.Path),
            "    project "+InputProjection("Item1",leftFields),
            "    join on "+RelName("Item1_"+left.Key)+" == "+RelName("Item2_"+right.Key),
            "        "+RelPath(right.Path),
            "        project "+InputProjection("Item2",rightFields),
            "    project "+string.Join(", ",output)
        ],left.Collation is null?[]:["結合キーの SQL 照合順序 "+left.Collation+" は Relation の値の等価性に変更"]);
    }

    private static JoinInput? ReadJoinInput(SemanticModel model,ExpressionSyntax expression,ExpressionSyntax keyExpression,string receiver,
        IReadOnlyDictionary<string,RelationalTableConversion> tables){
        if(AccessParts(Unparenthesize(expression)) is not [var root,"Database",..var path]||root!=receiver||
            model.GetSymbolInfo(expression).Symbol is not IPropertySymbol||keyExpression is not SimpleLambdaExpressionSyntax{ExpressionBody:{} key} lambda){return null;}
        var name=string.Join(".",path);
        if(!tables.TryGetValue(name,out var table)){return null;}
        string? collation=null;
        if(Unparenthesize(key) is InvocationExpressionSyntax collated&&IsCall(model,collated,SqlFunctions+"SqlCollation","GroupKey")&&
            collated.Expression is MemberAccessExpressionSyntax{Expression:InvocationExpressionSyntax get}&&IsCall(model,get,SqlFunctions+"SqlCollation","Get")&&
            get.ArgumentList.Arguments is [var sqlName]&&model.GetConstantValue(sqlName.Expression) is{HasValue:true,Value:string value}&&
            collated.ArgumentList.Arguments is [var inner]){collation=value;key=inner.Expression;}
        if(AccessParts(WithoutTextConversion(model,key)) is not [var keyVariable,var column]||keyVariable!=lambda.Parameter.Identifier.ValueText){return null;}
        var columns=table.RetainedColumns.ToHashSet(StringComparer.Ordinal);
        if(!columns.Contains(column)){return null;}
        return new(name,columns,column,collation,table.KeyColumns);
    }

    // 取込済みの部署ビューの形を束縛して読む。文字列による式の置換や SQL 原文への依存は避ける。
    private static ConvertedQuery? ConvertNullFilteredJoinView(QueryMember query,SemanticModel model,ExpressionSyntax expression,
        IReadOnlyDictionary<string,RelationalTableConversion> tables,RelationalTableConversion? projection,HashSet<string> occupied){
        if(Unparenthesize(expression) is not InvocationExpressionSyntax project||!IsRowProjection(model,project)||
            project.ArgumentList.Arguments is not [var source,var selector]||
            Unparenthesize(source.Expression) is not InvocationExpressionSyntax filter||!IsCall(model,filter,"Seamless.Linq.Set","Where")||
            filter.Expression is not MemberAccessExpressionSyntax filterMember||
            filter.ArgumentList.Arguments is not [var condition]||condition.Expression is not SimpleLambdaExpressionSyntax{ExpressionBody:{} test} predicate||
            selector.Expression is not SimpleLambdaExpressionSyntax{ExpressionBody:ObjectCreationExpressionSyntax creation} result||
            model.GetSymbolInfo(creation).Symbol is not IMethodSymbol constructor||!SymbolEqualityComparer.Default.Equals(constructor.ContainingType,query.Result)||
            creation.Initializer is not null||creation.ArgumentList?.Arguments is not{} arguments||arguments.Count!=constructor.Parameters.Length){
            return null;
        }
        var inputs=new List<ViewInput>();
        var joins=new List<ViewJoin>();
        var leaves=ReadInputs(filterMember.Expression);
        if(leaves is null||joins.Count<2){return null;}

        test=Unparenthesize(test);
        if(test is BinaryExpressionSyntax equal&&equal.IsKind(SyntaxKind.EqualsExpression)&&
            model.GetConstantValue(equal.Right) is{HasValue:true,Value:true}){
            test=Unparenthesize(equal.Left);
        }
        if(NullTestedValue(test) is not{} checkedValue){return null;}
        checkedValue=Unparenthesize(checkedValue);
        if(checkedValue is InvocationExpressionSyntax from&&IsCall(model,from,SqlFunctions+"SqlTemporal","FromDateOnly")&&
            from.ArgumentList.Arguments is [var date]){
            checkedValue=date.Expression;
        }
        if(Resolve(leaves,checkedValue,predicate.Parameter.Identifier.ValueText) is not{} tested||
            !tested.Input.Table.OptionalRelations.TryGetValue(tested.Column,out var absentRelation)){return null;}

        var required=new List<string>();
        var optional=new List<(ViewInput Input,string Column,string Name,string Relation)>();
        for(var index=0;index<arguments.Count;index++){
            var argument=arguments[index];
            if(argument.NameColon is not null||ProjectionColumn(model,WithoutDateOnlyRoundTrip(model,argument.Expression)) is not{} field||
                Resolve(leaves,field,result.Parameter.Identifier.ValueText) is not{} selected){return null;}
            var name=constructor.Parameters[index].Name;
            if(selected.Input.Table.OptionalRelations.TryGetValue(selected.Column,out var relation)){
                optional.Add((selected.Input,selected.Column,name,relation));
            }else{
                if(!selected.Input.Table.RetainedColumns.Contains(selected.Column,StringComparer.Ordinal)){return null;}
                selected.Input.Columns.Add(selected.Column);
                required.Add(RelName(name)+" = "+RelName(selected.Input.Alias(selected.Column)));
            }
        }

        var keys=inputs.SelectMany(input=>input.Table.KeyColumns.Select(input.Alias)).ToArray();
        if(constructor.Parameters.Any(parameter=>keys.Contains(parameter.Name,StringComparer.Ordinal))){return null;}
        var lines=new List<string>{RelName(query.Member.Name)+" ="};
        WriteInput(inputs[0],"    ");
        foreach(var join in joins){
            lines.Add("    join on "+RelName(join.LeftKey)+" == "+RelName(join.RightKey));
            WriteInput(join.Right,"        ");
        }
        lines.Add("    project "+string.Join(", ",required.Concat(keys.Select(RelName))));
        var notes=new List<string>{
            "NULL 判定は "+absentRelation+" に親キーと一致する行がないことを not matching で判定",
            "元の各表の主キーを出力に残して明細を識別",
        };
        foreach(var item in optional){
            var helper=ReserveRelationName(occupied,query.Schema,query.Member.Name+"_"+item.Name);
            lines.Add(RelName(helper)+" =");
            lines.Add("    "+RelName(query.Member.Name));
            lines.Add("    join on "+string.Join(" && ",item.Input.Table.KeyColumns.Select(key=>RelName(item.Input.Alias(key))+" == "+RelName("Aux_"+key))));
            lines.Add("        "+RelPath(item.Relation));
            lines.Add("        project "+InputProjection("Aux",item.Input.Table.KeyColumns.Append(item.Column)));
            lines.Add("    project "+string.Join(", ",keys.Select(RelName).Append(RelName(item.Name)+" = "+RelName("Aux_"+item.Column))));
            notes.Add(item.Name+" は "+QualifyRelation(query.Schema,helper)+" に分離");
        }
        if(inputs.Any(input=>input.Table.QueryProjection is not null)){
            notes.Add("Employee は社員IDと職名の射影 "+projection!.QueryProjection+" を使用");
        }
        return new(lines.ToArray(),notes.ToArray());

        void WriteInput(ViewInput input,string indent){
            lines.Add(indent+RelPath(input.Path));
            if(input==tested.Input){lines.Add(indent+"not matching "+RelPath(absentRelation));}
            lines.Add(indent+"project "+InputProjection("Source"+input.Index.ToString(CultureInfo.InvariantCulture),input.Columns.Order(StringComparer.Ordinal)));
        }

        Dictionary<string,ViewInput>? ReadInputs(ExpressionSyntax node){
            node=Unparenthesize(node);
            if(node is InvocationExpressionSyntax join&&IsCall(model,join,"Seamless.Linq.Set","JoinPairs")&&
                join.Expression is MemberAccessExpressionSyntax member&&join.ArgumentList.Arguments is [var right,var leftKey,var rightKey]&&
                leftKey.Expression is SimpleLambdaExpressionSyntax{ExpressionBody:{} leftBody} leftLambda&&
                rightKey.Expression is SimpleLambdaExpressionSyntax{ExpressionBody:{} rightBody} rightLambda){
                var left=ReadInputs(member.Expression);
                var next=ReadTable(right.Expression);
                if(left is null||next is null||
                    ProjectionColumn(model,leftBody) is not{} leftField||
                    ProjectionColumn(model,rightBody) is not{} rightField||
                    Resolve(left,leftField,leftLambda.Parameter.Identifier.ValueText) is not{} leftColumn||
                    Resolve(new(StringComparer.Ordinal){{"",next}},rightField,rightLambda.Parameter.Identifier.ValueText) is not{} rightColumn||
                    !leftColumn.Input.Table.RetainedColumns.Contains(leftColumn.Column,StringComparer.Ordinal)||
                    !next.Table.RetainedColumns.Contains(rightColumn.Column,StringComparer.Ordinal)){return null;}
                leftColumn.Input.Columns.Add(leftColumn.Column);
                next.Columns.Add(rightColumn.Column);
                joins.Add(new(next,leftColumn.Input.Alias(leftColumn.Column),next.Alias(rightColumn.Column)));
                var joined=new Dictionary<string,ViewInput>(StringComparer.Ordinal){{"Item2",next}};
                foreach(var (path,input) in left){joined.Add(path.Length==0?"Item1":"Item1."+path,input);}
                return joined;
            }
            var table=ReadTable(node);
            if(table is null){return null;}
            return new(StringComparer.Ordinal){{"",table}};
        }
        ViewInput? ReadTable(ExpressionSyntax node){
            node=Unparenthesize(node);
            if(AccessParts(node) is not [var root,"Database",..var path]||root!=query.Receiver||
                model.GetSymbolInfo(node).Symbol is not IPropertySymbol){return null;}
            var name=string.Join(".",path);
            if(!tables.TryGetValue(name,out var table)){
                if(projection is null||projection.Source!=name){return null;}
                table=projection;
            }
            var input=new ViewInput(table.QueryProjection??name,table,inputs.Count);
            inputs.Add(input);
            return input;
        }
    }

    private static (ViewInput Input,string Column)? Resolve(Dictionary<string,ViewInput> leaves,ExpressionSyntax expression,string parameter){
        if(AccessParts(Unparenthesize(expression)) is not [var root,..var path,var column]||root!=parameter||
            !leaves.TryGetValue(string.Join(".",path),out var input)){return null;}
        return (input,column);
    }

    private static ExpressionSyntax? NullTestedValue(ExpressionSyntax test)=>test switch{
        IsPatternExpressionSyntax{Pattern:ConstantPatternSyntax pattern} check when pattern.Expression.IsKind(SyntaxKind.NullLiteralExpression)=>check.Expression,
        BinaryExpressionSyntax equal when equal.IsKind(SyntaxKind.EqualsExpression)&&equal.Right.IsKind(SyntaxKind.NullLiteralExpression)=>equal.Left,
        _=>null
    };

    private static ExpressionSyntax WithoutDateOnlyRoundTrip(SemanticModel model,ExpressionSyntax expression){
        if(Unparenthesize(expression) is InvocationExpressionSyntax to&&IsCall(model,to,SqlFunctions+"SqlTemporal","ToDateOnly")&&
            to.ArgumentList.Arguments is [var inner]&&Unparenthesize(inner.Expression) is InvocationExpressionSyntax from&&
            IsCall(model,from,SqlFunctions+"SqlTemporal","FromDateOnly")&&from.ArgumentList.Arguments is [var original]){
            return original.Expression;
        }
        return expression;
    }

    private static ExpressionSyntax? ProjectionColumn(SemanticModel model,ExpressionSyntax expression){
        expression=Unparenthesize(expression);
        while(expression is CastExpressionSyntax cast){
            var before=ValueType(model.GetTypeInfo(cast.Expression).Type);
            var after=ValueType(model.GetTypeInfo(cast).Type);
            if(before is null||after is null||(!SymbolEqualityComparer.Default.Equals(before,after)&&
                !(before.ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit"&&after.SpecialType==SpecialType.System_Boolean)&&
                !(IsFixedDecimal(before)&&after.SpecialType==SpecialType.System_Decimal))){return null;}
            expression=Unparenthesize(cast.Expression);
        }
        return WithoutTextConversion(model,expression);
    }

    // 変換先の列は文字列なので、長さを決めた文字から文字列への変換は要らない。
    private static ExpressionSyntax WithoutTextConversion(SemanticModel model,ExpressionSyntax expression){
        expression=Unparenthesize(expression);
        var source=expression switch{
            InvocationExpressionSyntax{ArgumentList.Arguments.Count:0,Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"ToString"} member}=>member.Expression,
            ConditionalAccessExpressionSyntax{WhenNotNull:InvocationExpressionSyntax{ArgumentList.Arguments.Count:0,
                Expression:MemberBindingExpressionSyntax{Name.Identifier.ValueText:"ToString"}}} access=>access.Expression,
            _=>null
        };
        return source is not null&&IsFixedText(ValueType(model.GetTypeInfo(source).Type))?Unparenthesize(source):expression;
    }

    private static ITypeSymbol? ValueType(ITypeSymbol? type)=>type is INamedTypeSymbol named&&named.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T
        ?named.TypeArguments[0]:type;
    // 重なる行を残す射影。SQL Server から取り込んだ C# は Enumerable.Select、以前に取り込んだものは ProjectRows で書いてある。
    private static bool IsRowProjection(SemanticModel model,InvocationExpressionSyntax invocation)=>
        IsCall(model,invocation,"System.Linq.Enumerable","Select")||IsCall(model,invocation,SqlFunctions+"SqlProjection","ProjectRows");
    private static bool IsCall(SemanticModel model,InvocationExpressionSyntax invocation,string owner,string name)=>
        model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method&&method.Name==name&&(method.ReducedFrom??method).ContainingType.ToDisplayString()==owner;

    private static ExpressionSyntax Unparenthesize(ExpressionSyntax expression){
        while(expression is ParenthesizedExpressionSyntax parenthesized){expression=parenthesized.Expression;}
        return expression;
    }

    private static string[] AccessParts(ExpressionSyntax expression){
        var parts=new List<string>();
        while(expression is MemberAccessExpressionSyntax{ Name:IdentifierNameSyntax name } member){parts.Add(name.Identifier.ValueText);expression=member.Expression;}
        if(expression is not IdentifierNameSyntax identifier){return [];}
        parts.Add(identifier.Identifier.ValueText);
        parts.Reverse();
        return parts.ToArray();
    }

    private static string InputProjection(string side,IEnumerable<string> columns)=>string.Join(", ",columns.Select(column=>RelName(side+"_"+column)+" = "+RelName(column)));
    private static string RelName(string value)=>"`"+value+"`";
    private static string RelPath(string value)=>string.Join(".",value.Split('.').Select(RelName));
}
