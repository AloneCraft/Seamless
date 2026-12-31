namespace Shared.Scalable.Persisted.Collections.Dictionary;

public class DictionaryStringString
    :PersistedSerializedDictionaryScalable<DictionaryStrategy<StringDictTypeProvider,StringDictTypeProvider,string,string>,string,string>;

public class DictionaryStringInt32
    :PersistedSerializedDictionaryScalable<DictionaryStrategy<StringDictTypeProvider,IntDictTypeProvider,string,int>,string,int>;

public class DictionaryInt32String
    :PersistedSerializedDictionaryScalable<DictionaryStrategy<IntDictTypeProvider,StringDictTypeProvider,int,string>,int,string>;

public class DictionaryInt32Int32
    :PersistedBlittableDictionaryScalable<DictionaryStrategy<IntDictTypeProvider,IntDictTypeProvider,int,int>,int,int>;

public class DictionaryUnmanagedStructUnmanagedStruct
    :PersistedBlittableDictionaryScalable<DictionaryStrategy<UnmanagedStructDictTypeProvider,UnmanagedStructDictTypeProvider,UnmanagedStruct,UnmanagedStruct>,UnmanagedStruct,UnmanagedStruct>;

public class DictionaryManagedStructManagedStruct
    :PersistedSerializedDictionaryScalable<DictionaryStrategy<ManagedStructDictTypeProvider,ManagedStructDictTypeProvider,ManagedStruct,ManagedStruct>,ManagedStruct,ManagedStruct>;

public class DictionaryManagedClassManagedClass
    :PersistedSerializedDictionaryScalable<DictionaryStrategy<ManagedClassDictTypeProvider,ManagedClassDictTypeProvider,ManagedClass,ManagedClass>,ManagedClass,ManagedClass>;
