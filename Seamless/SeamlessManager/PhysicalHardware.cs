namespace Seamless.Management;

/// <summary>
/// OS が報告した機器の情報。読めなかった値は null にして、推定で埋めない。
/// 接続の速さのように省電力で変わる値を含むため、物理構成の指紋には入れない。
/// </summary>
public sealed record PhysicalHardware(PhysicalProcessorPackage[] Packages,PhysicalNumaNode[] NumaNodes,PhysicalCoreKind[] CoreKinds,
    PhysicalMemorySlot[] MemorySlots,PhysicalDevice[] Devices,ResourceLane[] Connections){
    public long? MemoryBytes{get;init;}
}
public sealed record PhysicalProcessorPackage(int Number,string? Name,int? BaseMegahertz,string[] Processors);
public sealed record PhysicalNumaNode(int Number,string[] Processors);
/// <summary>EfficiencyClass は OS の区分で、大きいほど性能を優先するコア。1種類だけの CPU では全部同じ値になる。</summary>
public sealed record PhysicalCoreKind(string[] Processors,int EfficiencyClass);
/// <summary>CapacityBytes が 0 の差し口は空き。</summary>
public sealed record PhysicalMemorySlot(string Slot,long? CapacityBytes,string? Type,int? RatedMegatransfers,int? ConfiguredMegatransfers);
/// <summary>Kind は Gpu、Network、Disk、Bridge。Id と ParentId は、ディスクの構成のレーンと同じ番号を使う。</summary>
public sealed record PhysicalDevice(string Id,string Kind,string Name,string? ParentId){
    public PhysicalPciLink? Link{get;init;}
    public long? CapacityBytes{get;init;}
    /// <summary>回転して読むディスクなら true。SSD なら false。</summary>
    public bool? Rotational{get;init;}
    public string? Bus{get;init;}
    /// <summary>ネットワークが今つながっている速さ。つながっていなければ null。</summary>
    public long? BitsPerSecond{get;init;}
}
public sealed record PhysicalPciLink(int? Generation,int? Width,int? MaximumGeneration,int? MaximumWidth);
/// <summary>5回以上測った値。Value は中央値、Minimum と Maximum は測った回の最小と最大。VariationPercent は、両端の1割を除いた幅の、中央値に対する割合。</summary>
public sealed record PhysicalProbeValue(double Value,double Minimum,double Maximum,int Samples,double VariationPercent);
public sealed record PhysicalMemoryProbeRequest(string Processor,bool LowLoadOnly=false);
/// <summary>State は Measured、HostLoad（PC が混んでいたので測っていない）のどちらか。</summary>
public sealed record PhysicalMemoryProbeReading(string Processor,string State,double? HostCpuPercent){
    public long Bytes{get;init;}
    public int Threads{get;init;}
    public PhysicalProbeValue? LatencyNanoseconds{get;init;}
    public PhysicalProbeValue? SingleBytesPerSecond{get;init;}
    public PhysicalProbeValue? TotalBytesPerSecond{get;init;}
    public DateTimeOffset ObservedAt{get;init;}
}
/// <summary>Run が false なら、書く場所と大きさだけを返し、何も書かない。</summary>
public sealed record PhysicalDiskProbeRequest(string Volume,bool Run=false,bool LowLoadOnly=false);
/// <summary>State は Ready、NoSpace、HostLoad、Measured のどれか。</summary>
public sealed record PhysicalDiskProbeReading(string Volume,string Directory,long Bytes,string State,double? HostCpuPercent=null){
    public PhysicalProbeValue? SequentialBytesPerSecond{get;init;}
    public PhysicalProbeValue? RandomNanoseconds{get;init;}
    public DateTimeOffset ObservedAt{get;init;}
}
