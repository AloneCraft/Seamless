namespace Shared.Scalable.Partitioned.Collections.Dictionary;

public class DictionaryStringString
    :PartitionedDictionaryScalable<DictionaryStrategy<StringDictTypeProvider,StringDictTypeProvider,string,string>,string,string>;

public class DictionaryStringInt32
    :PartitionedDictionaryScalable<DictionaryStrategy<StringDictTypeProvider,IntDictTypeProvider,string,int>,string,int>;

public class DictionaryInt32String
    :PartitionedDictionaryScalable<DictionaryStrategy<IntDictTypeProvider,StringDictTypeProvider,int,string>,int,string>;

public class DictionaryInt32Int32
    :PartitionedDictionaryScalable<DictionaryStrategy<IntDictTypeProvider,IntDictTypeProvider,int,int>,int,int>;

public class DictionaryUnmanagedStructUnmanagedStruct
    :PartitionedDictionaryScalable<DictionaryStrategy<UnmanagedStructDictTypeProvider,UnmanagedStructDictTypeProvider,UnmanagedStruct,UnmanagedStruct>,UnmanagedStruct,UnmanagedStruct>;

public class DictionaryManagedStructManagedStruct
    :PartitionedDictionaryScalable<DictionaryStrategy<ManagedStructDictTypeProvider,ManagedStructDictTypeProvider,ManagedStruct,ManagedStruct>,ManagedStruct,ManagedStruct>;

public class DictionaryManagedClassManagedClass
    :PartitionedDictionaryScalable<DictionaryStrategy<ManagedClassDictTypeProvider,ManagedClassDictTypeProvider,ManagedClass,ManagedClass>,ManagedClass,ManagedClass>;
