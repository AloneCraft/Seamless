namespace Seamless.TestKit;

/// <summary>集合の要素を番号から作る。</summary>
public interface IHashSetValueProvider<T>
    where T : IEquatable<T> {
    static abstract T Create(int i);
}
public readonly struct Int32HashSetValueProvider:IHashSetValueProvider<int> {
    public static int Create(int i) => i;
}
public readonly struct StringHashSetValueProvider:IHashSetValueProvider<string> {
    public static string Create(int i) => i.ToString();
}
public readonly struct UnmanagedStructHashSetValueProvider:IHashSetValueProvider<UnmanagedStruct> {
    public static UnmanagedStruct Create(int i) => new() { Value=i };
}
public readonly struct ManagedStructHashSetValueProvider:IHashSetValueProvider<ManagedStruct> {
    public static ManagedStruct Create(int i) => new() { Name=$"N{i}" };
}
public readonly struct ManagedClassHashSetValueProvider:IHashSetValueProvider<ManagedClass> {
    public static ManagedClass Create(int i) => new() { Name=$"C{i}" };
}
/// <summary>辞書のキーか値を番号から作る。</summary>
public interface IDictTypeProvider<T>
    where T : IEquatable<T> {
    static abstract T Create(int i);
}
public readonly struct IntDictTypeProvider:IDictTypeProvider<int> {
    public static int Create(int i) => i;
}
public readonly struct StringDictTypeProvider:IDictTypeProvider<string> {
    public static string Create(int i) => i.ToString();
}
public readonly struct UnmanagedStructDictTypeProvider:IDictTypeProvider<UnmanagedStruct> {
    public static UnmanagedStruct Create(int i) => new() { Value=i };
}
public readonly struct ManagedStructDictTypeProvider:IDictTypeProvider<ManagedStruct> {
    public static ManagedStruct Create(int i) => new() { Name=$"N{i}" };
}
public readonly struct ManagedClassDictTypeProvider:IDictTypeProvider<ManagedClass> {
    public static ManagedClass Create(int i) => new() { Name=$"C{i}" };
}
/// <summary>辞書のキーと値の組を番号から作る。</summary>
public interface IDictTestStrategy<TKey, TValue>
    where TKey : IEquatable<TKey>
    where TValue : IEquatable<TValue> {
    static abstract TKey K(int i);
    static abstract TValue V(int i);
}
public readonly struct DictionaryStrategy<TKeyProvider, TValueProvider, TKey, TValue>:IDictTestStrategy<TKey,TValue>
    where TKeyProvider : IDictTypeProvider<TKey>
    where TValueProvider : IDictTypeProvider<TValue>
    where TKey : IEquatable<TKey>
    where TValue : IEquatable<TValue> {
    public static TKey K(int i) => TKeyProvider.Create(i);
    public static TValue V(int i) => TValueProvider.Create(i);
}
