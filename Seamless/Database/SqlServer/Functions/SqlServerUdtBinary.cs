using Microsoft.SqlServer.Types;
using System.Runtime.CompilerServices;
using Seamless.Execution;
using Seamless.Execution.Codecs;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server 固有の値型と SQL エンジンが受け渡すバイナリー表現を変換する。</summary>
public static class SqlServerUdtBinary{
    private static readonly ConditionalWeakTable<Type,HashSet<Type>> StoredTypes=new();
    internal static Type? ClrType(string? name)=>name switch{
        "hierarchyid"=>typeof(SqlHierarchyId),
        "geometry"=>typeof(SqlGeometry),
        "geography"=>typeof(SqlGeography),
        _=>null
    };

    internal static string? SqlName(Type type)=>type==typeof(SqlHierarchyId)?"hierarchyid"
        :type==typeof(SqlGeometry)?"geometry":type==typeof(SqlGeography)?"geography":null;

    internal static bool IsUdt(Type type)=>SqlName(type) is not null;

    // 接続や行で受け渡す形。階層型と空間型だけをバイト列にし、ほかの値はそのまま返す。
    internal static object? Stored(object? value)=>value is not null&&IsUdt(value.GetType())?ToBinary(value):value;

    /// <summary>階層・平面・地理の値を SQL Server のバイナリー形式へ変換する。</summary>
    public static byte[]? ToBinary(object? value){
        Action<BinaryWriter>? write=value switch{
            SqlHierarchyId node when !node.IsNull=>node.Write,
            SqlGeometry geometry when !geometry.IsNull=>geometry.Write,
            SqlGeography geography when !geography.IsNull=>geography.Write,
            null or SqlHierarchyId or SqlGeometry or SqlGeography=>null,
            _=>throw new ArgumentException("SQL Server の階層型または空間型が必要です。",nameof(value))
        };
        if(write is null){return null;}
        using var stream=new MemoryStream();
        using var writer=new BinaryWriter(stream);
        write(writer);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>SQL の階層値をビューの CLR 値へ変換する。</summary>
    public static SqlHierarchyId? Hierarchy(byte[]? value)=>value is null?null:SqlHierarchyFunctions.Read(value);

    /// <summary>SQL の平面値をビューの CLR 値へ変換する。</summary>
    public static SqlGeometry? Geometry(byte[]? value)=>value is null?null:(SqlGeometry)FromBinary(typeof(SqlGeometry),value);

    /// <summary>SQL の地理値をビューの CLR 値へ変換する。</summary>
    public static SqlGeography? Geography(byte[]? value)=>value is null?null:(SqlGeography)FromBinary(typeof(SqlGeography),value);

    internal static object FromBinary(Type type,byte[] value){
        if(type==typeof(SqlHierarchyId)){return SqlHierarchyFunctions.Read(value);}
        using var stream=new MemoryStream(value,writable:false);
        using var reader=new BinaryReader(stream);
        if(type==typeof(SqlGeometry)){
            var geometry=new SqlGeometry();
            geometry.Read(reader);
            return geometry;
        }
        if(type==typeof(SqlGeography)){
            var geography=new SqlGeography();
            geography.Read(reader);
            return geography;
        }
        throw new ArgumentException("SQL Server の階層型または空間型が必要です。",nameof(type));
    }

    internal static void RegisterCodecs(CodecRegistry registry,Type container){
        var types=StoredTypes.GetValue(container,static type=>DatabaseTableDeclaration.ReadStoredCollections(type)
            .SelectMany(table=>table.Property.PropertyType.GenericTypeArguments[^1].GetProperties())
            .Select(static property=>Nullable.GetUnderlyingType(property.PropertyType)??property.PropertyType).Where(IsUdt)
            .ToHashSet());
        if(types.Contains(typeof(SqlHierarchyId))){registry.Register<SqlHierarchyId>(new HierarchyCodec());}
        if(types.Contains(typeof(SqlGeometry))){registry.Register<SqlGeometry>(new SpatialCodec<SqlGeometry>());}
        if(types.Contains(typeof(SqlGeography))){registry.Register<SqlGeography>(new SpatialCodec<SqlGeography>());}
    }

    /// <summary>SQL Server 固有の型の変換を全部登録した、保存と受け渡しの変換の組。</summary>
    internal static CodecRegistry CreateRegistry(){
        var registry=new CodecRegistry();
        registry.Register<SqlHierarchyId>(new HierarchyCodec());
        registry.Register<SqlGeometry>(new SpatialCodec<SqlGeometry>());
        registry.Register<SqlGeography>(new SpatialCodec<SqlGeography>());
        return registry;
    }
    internal readonly struct StoreSerializer<T>:global::Seamless.Collections.Serializers.IStrategy<T>{
        private static readonly CodecRegistry Registry=CreateRegistry();
        private static readonly IAdapter<T> Codec=Registry.Get<T>();
        // 同じ型のキーでは先頭の型情報と全長がともに固定の場合だけ途中のハッシュを共有する。
        private static class KeyLayout{
            internal static readonly int Length;
            internal static readonly ulong Prefix;
            static KeyLayout(){
                if(!Registry.HasFixedIntegerLayout(typeof(T))){return;}
                var size=Codec.GetEncodedLength(default!);
                if(size<32||size>128){return;}
                Span<byte> sample=stackalloc byte[size];
                Codec.Encode(default!,sample);
                Length=size;
                Prefix=global::Seamless.Collections.Partitioned.RowBytes.FoldHeader(sample);
            }
        }
        internal static ReadOnlySpan<byte> EncodeLookup(T key,Span<byte> buffer,out ulong hash){
            if(KeyLayout.Length==0){
                var bytes=Serialize(key,buffer);
                hash=global::Seamless.Collections.Partitioned.RowBytes.Hash(bytes);
                return bytes;
            }
            buffer=buffer[..KeyLayout.Length];
            Codec.Encode(key,buffer);
            hash=global::Seamless.Collections.Partitioned.RowBytes.HashAfterHeader(buffer,KeyLayout.Prefix);
            return buffer;
        }
        public static ReadOnlySpan<byte> Serialize(ref T value)=>Serialize(value,default);
        internal static ReadOnlySpan<byte> Serialize(T value,Span<byte> buffer){
            var length=Codec.GetEncodedLength(value);
            if(length>buffer.Length){
                buffer=new byte[length];
            }else{
                buffer=buffer[..length];
            }
            Codec.Encode(value,buffer);
            return buffer;
        }

        public static T Deserialize(ReadOnlySpan<byte> bytes)=>Codec.Decode(bytes);
    }

    private sealed class HierarchyCodec:IAdapter<SqlHierarchyId>{
        public string FormatId=>"sql-server-hierarchyid-binary-v1";
        public int GetEncodedLength(SqlHierarchyId value)=>ToBinary(value) is{} bytes?bytes.Length+1:0;
        public void Encode(SqlHierarchyId value,Span<byte> destination){
            if(ToBinary(value) is not{} bytes){return;}
            // SQL Server のルートは空のバイナリーで、NULL と区別するために先頭に値の印を置く。
            destination[0]=1;
            bytes.AsSpan().CopyTo(destination[1..]);
        }
        public SqlHierarchyId Decode(ReadOnlySpan<byte> source)=>source.IsEmpty?SqlHierarchyId.Null:source[0]==1
            ?SqlHierarchyFunctions.Read(source[1..].ToArray())
            :throw new InvalidDataException("hierarchyid の保存形式が正しくありません。");
    }

    private sealed class SpatialCodec<T>:IAdapter<T> where T:class{
        public string FormatId=>"sql-server-udt-binary-v1";
        public int GetEncodedLength(T value)=>ToBinary(value)?.Length??0;
        public void Encode(T value,Span<byte> destination)=>ToBinary(value).AsSpan().CopyTo(destination);
        public T Decode(ReadOnlySpan<byte> source){
            if(!source.IsEmpty){return (T)FromBinary(typeof(T),source.ToArray());}
            return (T)(object)(typeof(T)==typeof(SqlGeometry)?(object)SqlGeometry.Null:SqlGeography.Null);
        }
    }
}
