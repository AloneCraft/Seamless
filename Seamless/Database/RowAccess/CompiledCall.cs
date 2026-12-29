using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Seamless.Database;

/// <summary>
/// 公開した DLL のメソッドを、名前で選んで呼ぶ所の共通部品。メソッドごとに1回だけ直接呼ぶ処理を組み立てて使い回す。
/// メソッドの中で起きた例外は、包まずにそのまま出る。out と ref の引数は、呼んだ後の値を arguments に戻す。
/// </summary>
internal static class CompiledCall{
    private static readonly ConditionalWeakTable<MethodBase,Func<object?,object?[],object?>> Known=new();

    internal static object? Invoke(MethodBase method,object? target,params object?[] arguments)=>Known.GetValue(method,Build)(target,arguments);

    private static Func<object?,object?[],object?> Build(MethodBase method){
        var target=Expression.Parameter(typeof(object));
        var arguments=Expression.Parameter(typeof(object?[]));
        var parameters=method.GetParameters();
        var variables=new List<ParameterExpression>();
        var before=new List<Expression>();
        var after=new List<Expression>();
        var values=new Expression[parameters.Length];
        for(var index=0;index<parameters.Length;index++){
            var type=parameters[index].ParameterType;
            var given=Expression.ArrayAccess(arguments,Expression.Constant(index));
            if(!type.IsByRef){values[index]=Argument(given,type);continue;}
            var variable=Expression.Variable(type.GetElementType()!);
            variables.Add(variable);
            if(!parameters[index].IsOut){before.Add(Expression.Assign(variable,Argument(given,variable.Type)));}
            after.Add(Expression.Assign(given,Expression.Convert(variable,typeof(object))));
            values[index]=variable;
        }
        Expression call=method is MethodInfo called?Expression.Call(called.IsStatic?null:Expression.Convert(target,called.DeclaringType!),called,values)
            :Expression.New((ConstructorInfo)method,values);
        var result=Expression.Variable(typeof(object));
        variables.Add(result);
        call=call.Type==typeof(void)?Expression.Block(call,Expression.Assign(result,Expression.Constant(null)))
            :Expression.Assign(result,Expression.Convert(call,typeof(object)));
        return Expression.Lambda<Func<object?,object?[],object?>>(Expression.Block(variables,[..before,call,..after,result]),target,arguments).Compile();
    }

    private static Expression Argument(Expression value,Type type)=>Expression.Call(typeof(CompiledCall),nameof(Value),[type],value);

    // NULL は既定値にする。桁の狭い数は広い型へ入れる。どちらも MethodInfo.Invoke と同じ。
    private static T Value<T>(object? value)=>value switch{
        T typed=>typed,
        null=>default!,
        IConvertible when value.GetType().IsPrimitive&&(Nullable.GetUnderlyingType(typeof(T))??typeof(T)) is{IsPrimitive:true} type
            =>(T)Convert.ChangeType(value,type,global::System.Globalization.CultureInfo.InvariantCulture),
        _=>throw new ArgumentException($"{value.GetType()} の値は、{typeof(T)} の引数に渡せません。")
    };
}
