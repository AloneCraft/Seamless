using System.Linq.Expressions;
using System.Reflection;

// 生成された試験メンバーを型付きの呼び出しに束縛してから、試験側で実行する。
// 式の生成に渡すのは型とメソッド情報だけで、DBや行の値は実行時の入力にする。
internal static class CompiledFixtureCall{
    internal static object? Invoke(MethodInfo method,object? receiver,object?[] arguments)=>Bind(method).Invoke(receiver,arguments);

    internal static object? GetValue(PropertyInfo property,object? receiver)=>Invoke(property.GetMethod!,receiver,[]);

    internal static object? GetValue(FieldInfo field,object receiver){
        var target=Expression.Parameter(typeof(object),"receiver");
        var member=Expression.Field(Expression.Convert(target,field.DeclaringType!),field);
        return Expression.Lambda<Func<object,object?>>(Expression.Convert(member,typeof(object)),target).Compile()(receiver);
    }

    internal static BoundCall Bind(MethodInfo method,bool wrapTargetExceptions=true){
        var parameters=method.GetParameters();
        if(method.ContainsGenericParameters||method.ReturnType.IsByRef||parameters.Any(parameter=>parameter.ParameterType.IsByRef)){
            throw new ArgumentException("The fixture method must have a closed signature without by-reference parameters.",nameof(method));
        }
        var target=Expression.Parameter(typeof(object),"receiver");
        var values=Expression.Parameter(typeof(object[]),"arguments");
        var operands=new Expression[parameters.Length];
        for(var index=0;index<parameters.Length;index++){
            operands[index]=Expression.Convert(Expression.ArrayIndex(values,Expression.Constant(index)),parameters[index].ParameterType);
        }
        var instance=method.IsStatic?null:Expression.Convert(target,method.DeclaringType!);
        var call=Expression.Call(instance,method,operands);
        Expression body=method.ReturnType==typeof(void)
            ?Expression.Block(call,Expression.Constant(null,typeof(object)))
            :Expression.Convert(call,typeof(object));
        var invoke=Expression.Lambda<Func<object?,object?[],object?>>(body,target,values).Compile();
        return new(invoke,parameters.Length,wrapTargetExceptions);
    }

    internal sealed class BoundCall(Func<object?,object?[],object?> invoke,int argumentCount,bool wrapTargetExceptions){
        internal object? Invoke(object? receiver,object?[] arguments){
            if(argumentCount!=arguments.Length){throw new TargetParameterCountException();}
            try{return invoke(receiver,arguments);}
            catch(Exception error) when(wrapTargetExceptions){throw new TargetInvocationException(error);}
        }
    }
}
