using System.Buffers.Binary;
using System.Text;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class PhysicalHardwareReading{
    [Fact]
    public void MemorySlotsKeepEmptyAndUnknownSlotsApart(){
        var normal=Slot("DIMM A",16384,0x22,5600,5200);
        var large=Slot("DIMM B",0x7FFF,0x1A,0,0);
        BinaryPrimitives.WriteUInt32LittleEndian(large.AsSpan(0x1C),65536);
        byte[] table=[..Other(),..normal,..large,..Slot("DIMM C",0,2,0,0),..Slot("DIMM D",0xFFFF,0x99,0xFFFF,0),127,4,0,0,0,0];
        Assert.Equal([
            new("DIMM A",16L<<30,"DDR5",5600,5200),
            new("DIMM B",64L<<30,"DDR4",null,null),
            new("DIMM C",0,null,null,null),
            new("DIMM D",null,null,null,null)
        ],PhysicalHardwareInventory.ReadMemorySlots(table));
        // 途中で切れた表や、長さの壊れた表でも、読めた分だけを返す。
        for(var length=0;length<table.Length;length++){
            Assert.True(PhysicalHardwareInventory.ReadMemorySlots(table.AsSpan(0,length)).Length<=4);
        }
        Assert.Empty(PhysicalHardwareInventory.ReadMemorySlots([17,2,0,0]));

        static byte[] Slot(string name,ushort size,byte type,ushort rated,ushort configured){
            var record=new byte[0x28];
            record[0]=17;
            record[1]=0x28;
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x0C),size);
            record[0x10]=2;
            record[0x12]=type;
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x15),rated);
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x20),configured);
            return [..record,..Encoding.UTF8.GetBytes("製造元\0"+name+"\0\0")];
        }
        static byte[] Other()=>[1,4,0,0,0,0];
    }

    [Theory]
    [InlineData("2.5 GT/s PCIe",1)]
    [InlineData("8.0 GT/s PCIe",3)]
    [InlineData("32.0 GT/s PCIe",5)]
    [InlineData("Unknown",null)]
    [InlineData(null,null)]
    public void LinuxLinkSpeedBecomesGeneration(string? speed,int? generation)=>Assert.Equal(generation,PhysicalHardwareInventory.LinuxGeneration(speed));

    [Fact]
    public void HardwareReadingCoversEveryProcessorOnce(){
        var diagnostics=new List<string>();
        var hardware=PhysicalHardwareInventory.Read(PhysicalStorageTopology.Read([],diagnostics,default),diagnostics,default);
        if(!OperatingSystem.IsWindows()&&!OperatingSystem.IsLinux()){return;}
        var expected=PhysicalProcessorInventory.Read(diagnostics,default).Where(lane=>lane.Kind=="PhysicalCore").SelectMany(lane=>lane.Topology!["Processors"].Split(';')).Order().ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected,hardware.CoreKinds.SelectMany(kind=>kind.Processors).Order());
        Assert.Equal(expected,hardware.Packages.SelectMany(package=>package.Processors).Order());
        Assert.True(hardware.MemoryBytes>0);
        Assert.Equal(hardware.Devices.Length,hardware.Devices.DistinctBy(device=>device.Id).Count());
    }

    [Fact]
    public void DiskProbeShowsThePlanFirstAndLeavesNothingBehind(){
        if(!OperatingSystem.IsWindows()){
            Assert.Equal("Unsupported",Assert.Throws<ManagementException>(()=>PhysicalCoreProbe.MeasureDisk(new("/"),default)).Code);
            return;
        }
        var volume=Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Equal("InvalidRequest",Assert.Throws<ManagementException>(()=>PhysicalCoreProbe.MeasureDisk(new(volume+"Windows"),default)).Code);
        var plan=PhysicalCoreProbe.MeasureDisk(new(volume),default);
        if(plan.State=="NoSpace"){return;}
        var existed=Directory.Exists(plan.Directory);
        Assert.Equal("Ready",plan.State);
        var measured=PhysicalCoreProbe.MeasureDisk(new(volume,true),default);
        Assert.Equal("Measured",measured.State);
        Assert.InRange(measured.Bytes,1,plan.Bytes);
        Assert.True(measured.SequentialBytesPerSecond!.Value>0&&measured.RandomNanoseconds!.Samples>=5);
        using(var cancellation=new CancellationTokenSource(250)){
            Assert.ThrowsAny<OperationCanceledException>(()=>PhysicalCoreProbe.MeasureDisk(new(volume,true),cancellation.Token));
        }
        Assert.Equal(existed,Directory.Exists(plan.Directory));
        Assert.True(!existed||!Directory.EnumerateFiles(plan.Directory).Any());
    }

    [Fact]
    public void MemoryProbeReportsRangesFromTheSelectedProcessor(){
        var processors=PhysicalCoreProbe.AllowedProcessors();
        if(processors.Length==0){
            Assert.Equal("Unsupported",Assert.Throws<ManagementException>(()=>PhysicalCoreProbe.MeasureMemory(new("0,0"),default)).Code);
            return;
        }
        Assert.Equal("InvalidRequest",Assert.Throws<ManagementException>(()=>PhysicalCoreProbe.MeasureMemory(new("0,999"),default)).Code);
        PhysicalMemoryProbeReading reading;
        try{reading=PhysicalCoreProbe.MeasureMemory(new(processors[^1]),default);}
        catch(ManagementException error)when(error.Code=="Unavailable"){return;}
        Assert.Equal(processors[^1],reading.Processor);
        foreach(var value in new[]{reading.LatencyNanoseconds!,reading.SingleBytesPerSecond!,reading.TotalBytesPerSecond!}){
            Assert.True(value.Minimum>0&&value.Minimum<=value.Value&&value.Value<=value.Maximum);
        }
    }

    // 混んだ PC の値を、確かな値として配置の判断や推定に使わせない。
    [Fact]
    public void ABusyOrUnknownHostNeverGivesASettledValue(){
        Assert.Equal([true,false,false,true],new double?[]{null,0,15,15.1}.Select(PhysicalCoreProbe.IsBusy));
        var processors=PhysicalCoreProbe.AllowedProcessors();
        if(processors.Length<2){return;}
        PhysicalCoreMeasurement pair;
        try{pair=PhysicalCoreProbe.Measure(new(processors[0],processors[^1]),default);}
        catch(ManagementException error)when(error.Code=="Unavailable"){return;}
        foreach(var window in new[]{pair.LatencyWindow!,pair.BandwidthWindow!}){
            Assert.True(window.Provisional||!PhysicalCoreProbe.IsBusy(window.HostCpuPercent));
        }
    }
}
