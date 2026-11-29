namespace Seamless.Database.Query;

internal static class CompiledSqlGrouping{
    internal delegate IEnumerable<(object?[] Values,object?[] Keys)> GroupRows(IEnumerable<EvalFrame> rows,
        Func<EvalFrame,object?[]>? groupKey,Func<object?[]?,object?[],int> compare,
        Func<AggregateState[]> begin,EvalFrame emptyFrame,Action<AggregateState,EvalFrame> add,
        Func<EvalFrame,AggregateState[],EvalFrame> finish,Func<EvalFrame,(object?[] Values,object?[] Keys)?> project);

    private static readonly Lazy<GroupRows> group=new(()=>CompiledSqlProjection.Compile<GroupRows>(Source,"SqlGrouping",typeof(EvalFrame),typeof(AggregateState)));
    internal const string Source="""
        #nullable enable
        using System;
        using System.Collections.Generic;

        public static class SqlGrouping
        {
            public static IEnumerable<(object?[] Values, object?[] Keys)> Run<TFrame, TState>(IEnumerable<TFrame> rows,
                Func<TFrame, object?[]>? groupKey, Func<object?[]?, object?[], int> compare,
                Func<TState[]> begin, TFrame emptyFrame, Action<TState, TFrame> add,
                Func<TFrame, TState[], TFrame> finish,
                Func<TFrame, (object?[] Values, object?[] Keys)?> project) where TState : IDisposable
            {
                TState[]? states = null;
                object?[]? key = null;
                var first = emptyFrame;
                try
                {
                    foreach (var row in rows)
                    {
                        var next = groupKey?.Invoke(row);
                        if (states is not null && next is not null && compare(key, next) != 0)
                        {
                            var completed = Complete();
                            if (completed is { } value) yield return value;
                        }
                        if (states is null)
                        {
                            states = begin();
                            first = row;
                            key = next;
                        }
                        foreach (var state in states) add(state, row);
                    }

                    if (states is null && groupKey is null) states = begin();
                    if (states is not null && Complete() is { } last) yield return last;
                }
                finally
                {
                    Release();
                }

                (object?[] Values, object?[] Keys)? Complete()
                {
                    TFrame completed;
                    try { completed = finish(first, states!); }
                    finally { Release(); }
                    return project(completed);
                }

                void Release()
                {
                    if (states is null) return;
                    foreach (var state in states) state.Dispose();
                    states = null;
                }
            }
        }
        """;

    internal static GroupRows For(Action<string,string?>? observe){
        observe?.Invoke("Compile",Source);
        return group.Value;
    }
}
