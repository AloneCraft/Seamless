using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

internal sealed class FiscalPredicateEvidence(string directory):IViewTranslator {
    private readonly SqlServerViewTranslator translator=new();
    public string Version=>this.translator.Version;

    public ViewTranslationResult Translate(ViewTranslationRequest request) {
        var result=this.translator.Translate(request);
        var child=request.Views.FirstOrDefault(target=>target.Schema=="dbo"&&target.View.Name=="vDMPrep");
        var parent=request.Views.FirstOrDefault(target=>target.Schema=="dbo"&&target.View.Name=="vAssocSeqLineItems");
        if(child is null||parent is null){return result;}

        const BindingFlags all=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
        var translatorType=typeof(SqlViewTranslator);
        var relation=typeof(SqlServerViewTranslator).GetMethod("Relation",all)!;
        var catalog=new TranslationCatalog(request.RootNamespace,request.ContainerType,request.DatabaseCollation,
            request.Relations.Select(item=>(CatalogRelation)relation.Invoke(null,[item])!)){
            SchemaIdentifiers=request.SchemaIdentifiers
        };
        var parse=translatorType.GetMethod("Parse",all)!;
        var binderType=translatorType.Assembly.GetType("Seamless.Database.SqlTranslation.SqlBinder",throwOnError:true)!;
        var constructor=binderType.GetConstructors(all&~BindingFlags.Static).Single();
        object? Property(object value,string name)=>value.GetType().GetProperty(name,all)!.GetValue(value);
        object Bind(string definition) {
            var parsed=(ITuple)parse.Invoke(null,[definition])!;
            var arguments=constructor.GetParameters().Select(parameter=>parameter.DefaultValue).ToArray();
            arguments[0]=catalog;
            arguments[1]=parsed[2];
            var binder=constructor.Invoke(arguments);
            var bound=binderType.GetMethod("BindQuery",all)!.Invoke(binder,[parsed[0],null,false])!;
            return binderType.GetMethod("Unify",all)!.Invoke(binder,[bound])!;
        }
        var childBound=Bind(child.View.Definition!);
        var parentBound=Bind(parent.View.Definition!);
        var safeScalar=translatorType.GetMethod("IsSafeScalar",all)!;
        var guardedScalar=translatorType.GetMethod("IsSafeProjectionScalar",all);
        var safeJoin=translatorType.GetMethod("IsSafeJoin",all)!;
        var declared=catalog.Find(child.Schema,child.View.Name)!.Columns;
        var items=((IEnumerable)Property(childBound,"Items")!).Cast<object>().Select((item,index)=>{
            var expression=Property(item,"Expression")!;
            var type=Property(expression,"Type");
            return new{
                name=Property(item,"Name"), expressionKind=expression.GetType().Name,
                expressionType=type,
                declaredType=index<declared.Count?declared[index].Type:null,
                equalDeclaredType=index<declared.Count&&Equals(type,declared[index].Type),
                safe=(bool)safeScalar.Invoke(null,[expression])!,
                safeAfterDefaultClockValidation=(bool?)guardedScalar?.Invoke(null,[expression,true])
            };
        }).ToArray();
        var parentWhere=Property(parentBound,"Where");
        var left=parentWhere?.GetType().GetProperty("Left",all)?.GetValue(parentWhere);
        var right=parentWhere?.GetType().GetProperty("Right",all)?.GetValue(parentWhere);
        var safeLiteral=translatorType.GetMethod("IsSafeIntegerLiteral",all)!;
        File.WriteAllText(Path.Combine(directory,"referenced-view.sql"),child.View.Definition!);
        File.WriteAllText(Path.Combine(directory,"consumer-view.sql"),parent.View.Definition!);
        File.WriteAllText(Path.Combine(directory,"fiscal-proof.json"),JsonSerializer.Serialize(new{
            childKind=childBound.GetType().Name,
            childWhere=Property(childBound,"Where")?.GetType().Name,
            safeJoin=(bool)safeJoin.Invoke(null,[Property(childBound,"From")])!,
            childProjection=items,
            parentKind=parentBound.GetType().Name,
            parentWhere=parentWhere?.GetType().Name,
            leftKind=left?.GetType().Name,
            rightKind=right?.GetType().Name,
            rightSafeIntegerLiteral=right is not null&&(bool)safeLiteral.Invoke(null,[right])!
        }));
        return result;
    }
}
