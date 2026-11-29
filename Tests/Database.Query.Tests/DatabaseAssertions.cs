// DBを使う処理はこの試験アセンブリ内で実行し、観測した例外や値をxUnitへ渡す。
internal static class DatabaseAssertions{
    internal static Exception? Exception(Action action){
        try{action();}
        catch(Exception error){return error;}
        return null;
    }

    internal static Exception? Exception(Func<object?> action)=>Exception((Action)(()=>{_ = action();}));

    internal static async Task<Exception?> ExceptionAsync(Func<Task> action){
        try{await action();}
        catch(Exception error){return error;}
        return null;
    }

    internal static T Throws<T>(Action action) where T:Exception=>Assert.IsType<T>(Exception(action));
    internal static T Throws<T>(Func<object?> action) where T:Exception=>Assert.IsType<T>(Exception(action));
    internal static T ThrowsAny<T>(Action action) where T:Exception=>Assert.IsAssignableFrom<T>(Exception(action));
    internal static T ThrowsAny<T>(Func<object?> action) where T:Exception=>Assert.IsAssignableFrom<T>(Exception(action));
    internal static async Task<T> ThrowsAsync<T>(Func<Task> action) where T:Exception=>Assert.IsType<T>(await ExceptionAsync(action));
    internal static async Task<T> ThrowsAnyAsync<T>(Func<Task> action) where T:Exception=>Assert.IsAssignableFrom<T>(await ExceptionAsync(action));

    internal static void Same(object? expected,object? actual)=>Assert.True(ReferenceEquals(expected,actual));
    internal static void NotSame(object? expected,object? actual)=>Assert.False(ReferenceEquals(expected,actual));

    internal static void Empty<T>(IEnumerable<T> rows){
        using var enumerator=rows.GetEnumerator();
        Assert.False(enumerator.MoveNext());
    }

    internal static T Single<T>(IEnumerable<T> rows){
        using var enumerator=rows.GetEnumerator();
        Assert.True(enumerator.MoveNext());
        var row=enumerator.Current;
        Assert.False(enumerator.MoveNext());
        return row;
    }
}
