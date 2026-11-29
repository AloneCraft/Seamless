namespace Seamless.Database.Query;

internal static class CompiledSqlUnion{
    internal delegate IEnumerable<object?[]> CombineRows(IEnumerable<object?[]> left,IEnumerable<object?[]> right,
        int columnCount,Func<object?,int,object?> convert,Func<IEnumerable<object?[]>,IEnumerable<object?[]>>? sort,
        Func<object?[]?,object?[],int> compare);

    private static readonly Lazy<CombineRows> combine=new(()=>CompiledSqlProjection.Compile<CombineRows>(Source,"SqlUnion"));
    internal const string Source="""
        #nullable enable
        using System;
        using System.Collections.Generic;

        public static class SqlUnion
        {
            public static IEnumerable<object?[]> Run(IEnumerable<object?[]> left, IEnumerable<object?[]> right,
                int columnCount, Func<object?, int, object?> convert, Func<IEnumerable<object?[]>, IEnumerable<object?[]>>? sort,
                Func<object?[]?, object?[], int> compare)
            {
                var rows = ConvertBoth();
                if (sort is null)
                {
                    foreach (var row in rows) yield return row;
                    yield break;
                }

                object?[]? previous = null;
                foreach (var row in sort(rows))
                {
                    if (previous is not null && compare(previous, row) == 0) continue;
                    previous = row;
                    yield return row;
                }

                IEnumerable<object?[]> ConvertBoth()
                {
                    foreach (var row in left) yield return ConvertRow(row);
                    foreach (var row in right) yield return ConvertRow(row);
                }

                object?[] ConvertRow(object?[] row)
                {
                    var values = new object?[columnCount];
                    for (var i = 0; i < values.Length; i++) values[i] = convert(row[i], i);
                    return values;
                }
            }
        }
        """;

    internal static CombineRows For(Action<string,string?>? observe){
        observe?.Invoke("Compile",Source);
        return combine.Value;
    }
}
