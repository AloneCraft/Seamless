namespace Shared.Scalable.Partitioned.Collections.Set;

public class SetInt32
    :PartitionedSetScalable<Int32HashSetValueProvider,int>;

public class SetString
    :PartitionedSetScalable<StringHashSetValueProvider,string>;

public class SetUnmanagedStruct
    :PartitionedSetScalable<UnmanagedStructHashSetValueProvider,UnmanagedStruct>;

public class SetManagedStruct
    :PartitionedSetScalable<ManagedStructHashSetValueProvider,ManagedStruct>;

public class SetManagedClass
    :PartitionedSetScalable<ManagedClassHashSetValueProvider,ManagedClass>;
