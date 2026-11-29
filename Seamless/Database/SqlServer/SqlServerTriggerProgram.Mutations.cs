using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.SqlServer;

internal sealed partial record SqlServerTriggerProgram{
    internal static string BindCondition(Expression condition,TriggerActionType operation,IReadOnlySet<string>? setColumns){
        return "SELECT CASE WHEN "+Sql(ResolveUpdatedColumns(condition))+" THEN 1 ELSE 0 END";

        Expression ResolveUpdatedColumns(Expression expression){
            if(expression is{Kind:ExpressionKind.ColumnUpdated,Name:{} column}){
                // INSERT は省略列も対象。UPDATE は SET の指定に従い、値の変更有無には依存しない。
                var updated=operation==TriggerActionType.Insert
                    ||operation==TriggerActionType.Update&&(setColumns is null||setColumns.Contains(column));
                return new(ExpressionKind.Compare,Operands:[new(ExpressionKind.Integer,Integer:1),
                    new(ExpressionKind.Integer,Integer:Convert.ToInt32(updated))]);
            }
            if(expression.Operands is not{} operands){return expression;}
            return expression with{Operands=operands.Select(ResolveUpdatedColumns).ToArray()};
        }
    }

    // 呼び出し側は式を最後まで評価してから、1回の書き込みとして適用する。
    internal sealed record Mutation(Relation Target,string[] Keys,MutationColumn[] Columns,string Query){
        private static readonly IEqualityComparer<object?[]> keyComparer=EqualityComparer<object?[]>.Create(
            StructuralComparisons.StructuralEqualityComparer.Equals,StructuralComparisons.StructuralEqualityComparer.GetHashCode);

        internal IEnumerable<(object?[] Key,object?[] Values)> Evaluate(ExecutionScope resources,SqlQueryPlan plan,IReadOnlyDictionary<string,object?>? parameters=null,
            ExecutionOptions? options=null){
            using var seen=this.Keys.Length==0?null:new BufferedKeys<object?[]>(resources,keyComparer);
            foreach(var result in plan.Execute(parameters,options).Rows){
                var key=result[..this.Keys.Length];
                // UPDATE FROM では結合先が複数でも、対象行の更新は1回。
                if(seen is not null){
                    if(seen.Contains(key)){continue;}
                    seen.Add(key);
                }
                var values=new object?[this.Columns.Length];
                var offset=key.Length;
                for(var index=0;index<values.Length;index++){
                    var value=result[offset++];
                    if(this.Columns[index].Xml is{} xml){value=xml.Adjust((string?)value,result[offset++]);}
                    values[index]=value;
                }
                yield return(key,values);
            }
        }
    }
    internal sealed record MutationColumn(string Name,XmlAdjustment? Xml=null);
    internal sealed record XmlAdjustment(string Namespace,string[] Path,bool Subtract,Expression? Input,string? FirstChild=null,string? ChildValue=null){
        private static readonly Regex Syntax=new(
            """\A\s*declare\s+default\s+element\s+namespace\s+"(?<ns>[^"]+)"\s*;\s*replace\s+value\s+of\s+\((?<path>(?:/[A-Za-z_][\w.-]*)+)\)\[1\]\s+with\s+data\(\k<path>\)\[1\]\s*(?<op>[+-])\s*sql:column\s*\(\s*"(?<alias>[A-Za-z_]\w*)\.(?<column>[A-Za-z_]\w*)"\s*\)\s*\z""",
            RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        private static readonly Regex InsertFirst=new(
            """\A\s*declare\s+default\s+element\s+namespace\s+"(?<ns>[^"]+)"\s*;\s*insert\s+<(?<child>[A-Za-z_][\w.-]*)>(?<value>[0-9]+(?:\.[0-9]+)?)</\k<child>>\s+as\s+first\s+into\s*\((?<path>(?:/[A-Za-z_][\w.-]*)+)\)\[1\]\s*\z""",
            RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

        internal static XmlAdjustment? Read(string query){
            var match=Syntax.Match(query);
            if(!match.Success){
                match=InsertFirst.Match(query);
                if(!match.Success){return null;}
                return new(match.Groups["ns"].Value,match.Groups["path"].Value[1..].Split('/'),false,null,
                    match.Groups["child"].Value,match.Groups["value"].Value);
            }
            return new(match.Groups["ns"].Value,match.Groups["path"].Value[1..].Split('/'),
                match.Groups["op"].Value=="-",new(ExpressionKind.Column,Name:match.Groups["column"].Value,Qualifier:match.Groups["alias"].Value));
        }

        internal string Adjust(string? xml,object? increment){
            if(xml is null){throw new SqlQueryException("The XML data type method 'modify' cannot be invoked on a null value.",5302);}
            if(this.FirstChild is{} child){return this.InsertFirstChild(xml,child);}
            using var input=new StringReader(xml);
            using var reader=XmlReader.Create(input,new(){DtdProcessing=DtdProcessing.Prohibit});
            var document=XDocument.Load(reader,LoadOptions.PreserveWhitespace);
            XNamespace ns=this.Namespace;
            IEnumerable<XElement> nodes=document.Elements(ns+this.Path[0]);
            foreach(var name in this.Path.Skip(1)){nodes=nodes.SelectMany(node=>node.Elements(ns+name));}
            if(nodes.FirstOrDefault() is not{} target){return xml;}
            if(increment is null){throw new SqlQueryException("An empty sequence cannot update a non-nillable XML element.",6320);}
            var initial=XmlConvert.ToDecimal(target.Value.Trim());
            var delta=Convert.ToDecimal(increment,CultureInfo.InvariantCulture);
            var updated=initial+delta;
            if(this.Subtract){updated=initial-delta;}
            target.Value=XmlConvert.ToString(updated);
            return document.ToString(SaveOptions.DisableFormatting);
        }

        private string InsertFirstChild(string xml,string child){
            // xml(CONTENT) は最上位の要素が複数あってもよい。
            using var input=new StringReader(xml);
            using var reader=XmlReader.Create(input,new(){ConformanceLevel=ConformanceLevel.Fragment,DtdProcessing=DtdProcessing.Prohibit});
            var document=new XmlDocument{PreserveWhitespace=true,XmlResolver=null};
            var fragment=document.CreateDocumentFragment();
            if(!reader.Read()){return xml;}
            while(!reader.EOF&&document.ReadNode(reader) is{} node){fragment.AppendChild(node);}
            IEnumerable<XmlElement> nodes=fragment.ChildNodes.OfType<XmlElement>().Where(element=>Matches(element,this.Path[0]));
            foreach(var name in this.Path.Skip(1)){
                nodes=nodes.SelectMany(element=>element.ChildNodes.OfType<XmlElement>().Where(child=>Matches(child,name)));
            }
            if(nodes.FirstOrDefault() is not{} target){return xml;}
            var value=document.CreateElement(child,this.Namespace);
            value.InnerText=this.ChildValue??string.Empty;
            target.PrependChild(value);
            return fragment.InnerXml;

            bool Matches(XmlElement element,string name)=>element.LocalName==name&&element.NamespaceURI==this.Namespace;
        }
    }

    internal static Mutation BindMutation(Statement statement,IReadOnlyList<string> keys){
        if(statement.Relations is not [{Schema:not null,Alias:null} target]){throw Unsupported();}
        if(statement.Kind==StatementKind.InsertFromInserted&&statement.Columns is {Length:>0} columns
            &&statement.Arguments is{} values&&columns.Length==values.Length){
            var from=" FROM [inserted]";
            if(statement.From is{} source){from=" FROM "+Sql(source);}
            return new(target,[],columns.Select(static name=>new MutationColumn(name)).ToArray(),
                "SELECT "+string.Join(",",values.Select(Sql))+from+Where(statement.Predicate));
        }
        if(statement.Kind!=StatementKind.Update||statement.Assignments is not{Length:>0} assignments
            ||keys.Count==0||statement.Predicate is null){throw Unsupported();}
        var table=Qualified(target.Schema,target.Name);
        var projections=keys.Select(key=>table+"."+Quote(key)).ToList();
        var updates=new MutationColumn[assignments.Length];
        for(var index=0;index<assignments.Length;index++){
            var assignment=assignments[index];
            if(!assignment.XmlModify){
                updates[index]=new(assignment.Name);
                projections.Add(Sql(assignment.Value));
                continue;
            }
            if(assignment.Value is not {Kind:ExpressionKind.Text,Name:{} query}||XmlAdjustment.Read(query) is not{} adjustment){
                throw Unsupported();
            }
            updates[index]=new(assignment.Name,adjustment);
            projections.Add(table+"."+Quote(assignment.Name));
            projections.Add(adjustment.Input is{} input?Sql(input):"NULL");
        }
        var fromClause=" FROM "+table;
        if(statement.From is{} joined){
            var source=Sql(joined);
            if(joined.Table is null){source="("+source+")";}
            fromClause+=" CROSS JOIN "+source;
        }
        return new(target,keys.ToArray(),updates,"SELECT "+string.Join(",",projections)+fromClause+Where(statement.Predicate));

        static string Where(Expression? condition){
            if(condition is null){return "";}
            return " WHERE "+Sql(condition);
        }
    }
}
