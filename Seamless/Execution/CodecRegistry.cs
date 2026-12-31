using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
namespace Seamless.Execution;
public sealed class CodecRegistry{
    /// <summary>形の番号。バイトの形を変えたら増やす。</summary>
    internal const string CanonicalFormat="seamless-binary-v2";
    /// <summary>登録契約を引き継ぎ、query固有型の解決cacheは子だけが所有する。</summary>
    public CodecRegistry Fork()=>this.Fork(null,null);
    public CodecRegistry Fork(ResourceBudget? budget,CancellationToken? cancellationToken){
        lock(this.gate){
            var child=new CodecRegistry();foreach(var pair in this.registered){child.registered.Add(pair.Key,pair.Value);}
            if(this.graphBudget is not null){child.graphBudget=budget??this.graphBudget;child.graphCancellation=cancellationToken??this.graphCancellation;}
            return child;
        }
    }
    private readonly object gate=new();
    private readonly Dictionary<Type,RegisteredCodec> registered=[];
    private readonly global::System.Collections.Concurrent.ConcurrentDictionary<Type,object> codecs=new();
    private readonly Dictionary<Type,object> originals=[];
    private readonly global::System.Collections.Concurrent.ConcurrentDictionary<Type,MemberInfo[]> members=new();
    private readonly global::System.Collections.Concurrent.ConcurrentDictionary<Type,CanonicalFieldReader> fieldReaders=new();
    private readonly global::System.Collections.Concurrent.ConcurrentDictionary<Type,CanonicalFieldWriter> fieldWriters=new();
    private bool frozen;
    private ResourceBudget? graphBudget;
    private CancellationToken graphCancellation;
    public bool UsesRecordGraphSerialization{get{lock(this.gate){return this.graphBudget is not null;}}}
    internal bool UsesDefaultInt32Codec=>this.graphBudget is null&&!this.registered.ContainsKey(typeof(int));
    public bool HasCustomCodecs{get{lock(this.gate){return this.graphBudget is not null||this.registered.Count!=0;}}}
    /// <summary>最初の型解決前に、全データを同じ版付き参照形式へ固定する。</summary>
    public void UseRecordGraphSerialization(ResourceBudget budget,CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(budget);
        lock(this.gate){
            if(this.frozen||this.registered.Count!=0||this.graphBudget is not null){throw new InvalidOperationException("Select the record graph profile before resolving or registering codecs.");}
            this.graphBudget=budget;this.graphCancellation=cancellationToken;
        }
    }
    /// <summary>既定codecがscalarと値型のfieldだけを読むことを確認する。参照graph/独自policyは逐次へ戻す。</summary>
    public bool CanUseParallelCodec<T>(){
        lock(this.gate){if(this.graphBudget is not null||this.registered.Count!=0){return false;}}
        return this.ParallelValue(typeof(T),new HashSet<Type>());
    }
    private bool ParallelValue(Type type,HashSet<Type> visiting){
        var nullable=Nullable.GetUnderlyingType(type);if(nullable is not null){return this.ParallelValue(nullable,visiting);}
        if(type.IsEnum||IsScalar(type)){return true;}
        if(!type.IsValueType||!IsOpened(type)||IsInlineArray(type)||!visiting.Add(type)){return false;}
        try{
            foreach(var member in this.GetMembers(type)){
                if(member is not FieldInfo field||IsFixedBuffer(field)||!this.ParallelValue(field.FieldType,visiting)){return false;}
            }
            return true;
        }finally{visiting.Remove(type);}
    }
    public void Register<T,TStrategy>(TStrategy strategy) where TStrategy:struct,Codecs.IStrategy<TStrategy,T>{this.Register<T>(new Codecs.Adapter<T,TStrategy>(strategy));}
    public void Register<T>(global::Seamless.Execution.Codecs.IAdapter<T> codec){
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentException.ThrowIfNullOrWhiteSpace(codec.FormatId);
        lock(this.gate){if(this.frozen||this.graphBudget is not null){throw new InvalidOperationException("Codecs cannot change after selecting a fixed profile or resolving the first codec.");}this.registered[typeof(T)]=new RegisteredCodec<T>(codec);}
    }
    public global::Seamless.Execution.Codecs.IAdapter<T> Get<T>(){
        if(this.codecs.TryGetValue(typeof(T),out var cached)){return(global::Seamless.Execution.Codecs.IAdapter<T>)cached;}
        lock(this.gate){
            if(this.codecs.TryGetValue(typeof(T),out cached)){return(global::Seamless.Execution.Codecs.IAdapter<T>)cached;}
            if(this.graphBudget is not null){
                var graph=new Codecs.RecordGraphCodec<T>(this.graphBudget,this.graphCancellation);_=graph.FormatId;
                this.frozen=true;this.codecs[typeof(T)]=graph;return graph;
            }
            if(Trial.SharesCodecs&&this.registered.Count==0){
                // 試し: 登録した変換がなければ、どの台帳でも同じコードになるので、型ごとに1回だけ作る
                var parts=SharedCodec<T>.Parts??=Tuple.Create(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalFormat+"|"+this.Schema(typeof(T),new HashSet<Type>()))),this.PrepareValueReader<T>(),this.PrepareValueWriter<T>());
                this.frozen=true;
                var shared=new CanonicalCodec<T>(this,parts.Item1,parts.Item2,parts.Item3);
                this.codecs[typeof(T)]=shared;
                return shared;
            }else{
            }
            var schema=this.Schema(typeof(T),new HashSet<Type>());this.frozen=true;
            var codec=new CanonicalCodec<T>(this,SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalFormat+"|"+schema)));
            this.codecs[typeof(T)]=codec;return codec;
        }
    }
    /// <summary>
    /// <see cref="Get"/> が書く値から、先頭の型の指紋を除いた形。版をまたぐ受け渡し（Database の RowTransfer）が、書き出しの形式 1 から使う。
    /// 値の形を変えるときは、書き出しの形式の番号も増やす。
    /// </summary>
    internal global::Seamless.Execution.Codecs.IAdapter<T> GetValue<T>(){
        if(this.UsesRecordGraphSerialization){
            throw new InvalidOperationException("The record graph profile has no canonical value form.");
        }else{
            _=this.Get<T>();
            return new CanonicalCodec<T>(this,[]);
        }
    }
    /// <summary>この型を、登録した変換で書くか。</summary>
    internal bool HasCodec(Type type){
        lock(this.gate){
            return this.registered.ContainsKey(type);
        }
    }
    /// <summary>列1つの型の説明。<see cref="GetValue"/> が書くバイトの意味が分かるように、保存の型の指紋にはない、中の列の名前と型引数も入れる。</summary>
    internal string DescribeValue(Type type){
        lock(this.gate){
            return this.Schema(type,new HashSet<Type>(),true);
        }
    }
    /// <summary>列1つを、<see cref="GetValue"/> の行の中と同じ形で書く。</summary>
    internal byte[] EncodeValue(Type type,object? value){
        var counter=new Encoder(default,true);
        this.Write(type,value,ref counter);
        var bytes=new byte[counter.Position];
        var writer=new Encoder(bytes,false);
        this.Write(type,value,ref writer);
        return bytes;
    }
    internal object? DecodeValue(Type type,ReadOnlySpan<byte> bytes){
        var reader=new Decoder(bytes);
        var value=this.Read(type,ref reader);
        if(reader.Remaining!=0){
            throw new InvalidDataException("Trailing codec data.");
        }else{
            return value;
        }
    }
    /// <summary>クエリの途中結果を一時ファイルへ退避するときの変換。読み戻すと、そろえていない元の値になる。書ける型は <see cref="Get"/> と同じ。</summary>
    internal global::Seamless.Execution.Codecs.IAdapter<T> GetOriginal<T>(){
        // 参照形式のほかの変換は、もともと値をそろえない
        var codec=this.Get<T>();
        if(codec is not Codecs.RecordGraphCodec<T>){
            return codec;
        }else{
        }
        lock(this.gate){
            if(this.originals.TryGetValue(typeof(T),out var cached)){
                return (global::Seamless.Execution.Codecs.IAdapter<T>)cached;
            }else{
                var original=new Codecs.OriginalRecordGraphCodec<T>(this.graphBudget!,this.graphCancellation);
                this.originals.Add(typeof(T),original);
                return original;
            }
        }
    }
    public bool CanEncode<T>(){
        try{this.Get<T>();return true;}
        catch(CodecUnavailableException){return false;}
        catch(NotSupportedException)when(this.UsesRecordGraphSerialization){return false;}
    }
    /// <summary>保存形式と同じ型固定の等価性。旧形式は従来の既定比較を使う。</summary>
    public IEqualityComparer<T> GetEqualityComparer<T>(){
        lock(this.gate){if(this.graphBudget is null){return EqualityComparer<T>.Default;}}
        return(Codecs.RecordGraphCodec<T>)this.Get<T>();
    }
    private string Schema(Type type,HashSet<Type> visiting,bool describes=false){
        if(this.registered.TryGetValue(type,out var custom)){return PersistedTypeIdentity.FullName(type)+"|custom:"+custom.FormatId;}
        if(type.IsPointer||type.IsByRefLike||!visiting.Add(type)){throw new CodecUnavailableException(type);}
        // 列を1つずつ書くこの形では、先頭の要素しか見えず、残りが黙って消える
        if(IsInlineArray(type)){throw new CodecUnavailableException(type,$"{type} は [InlineArray] の構造体で、要素を全部書く形が決まっていないので保存できません。この型の変換を登録してください。");}
        try{
            var nullable=Nullable.GetUnderlyingType(type);
            if(nullable is not null){return "nullable:"+this.Schema(nullable,visiting,describes);}
            if(type.IsEnum){return PersistedTypeIdentity.FullName(type)+"|enum:"+this.Schema(Enum.GetUnderlyingType(type),visiting,describes);}
            if(IsScalar(type)){return PersistedTypeIdentity.FullName(type);}
            if(type.IsArray&&type.GetArrayRank()==1){return "array:"+this.Schema(type.GetElementType()!,visiting,describes);}
            var anonymous=IsAnonymous(type);
            if(!anonymous&&!IsOpened(type)){throw new CodecUnavailableException(type);}
            var fields=this.GetMembers(type);
            if(fields.OfType<FieldInfo>().FirstOrDefault(IsFixedBuffer) is {} buffer){
                throw new CodecUnavailableException(type,$"{type} の {buffer.Name} は固定長バッファー（fixed）で、要素を全部書く形が決まっていないので保存できません。{type} の変換を登録してください。");
            }else{
            }
            string prefix="anonymous";
            if(!anonymous){
                var identity=type;
                if(type.IsGenericType){identity=type.GetGenericTypeDefinition();}
                prefix=PersistedTypeIdentity.AssemblySimpleName(identity)+":"+PersistedTypeIdentity.FullName(identity);
                if(describes&&type.IsGenericType){
                    prefix+="<"+string.Join(",",type.GetGenericArguments().Select(Collections.RowSamples.NameOf))+">";
                }else{
                }
            }
            return prefix+"{"+string.Join(";",fields.Select((member,index)=>(index+1)+":"+ColumnPrefix(member,describes)+this.Schema(MemberType(member),visiting,describes)))+"}";
        }finally{visiting.Remove(type);}
    }
    private static string ColumnPrefix(MemberInfo member,bool describes){
        if(!describes){
            return "";
        }else if(member is FieldInfo field){
            return Collections.RowSamples.ColumnName(field)+"=";
        }else{
            return member.Name+"=";
        }
    }
    private static bool IsScalar(Type type)=>type==typeof(string)||type==typeof(Guid)||type==typeof(decimal)||IsDecided(type)||Type.GetTypeCode(type) is TypeCode.Boolean or TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Char or TypeCode.Single or TypeCode.Double or TypeCode.DateTime;
    /// <summary>.NET の中の持ち方でなく、Seamless が書く形を決めている値型。</summary>
    private static bool IsDecided(Type type)=>type==typeof(DateTimeOffset)||type==typeof(DateOnly)||type==typeof(TimeOnly)||type==typeof(TimeSpan)||type==typeof(Half)||type==typeof(Int128)||type==typeof(UInt128);
    /// <summary>中の列に開いて書く値型。.NET の値型は、中の持ち方が版で変わるかもしれないので、公開の列だけでできている組とキー付きの値のほかは開かない。</summary>
    private static bool IsOpened(Type type)=>type.IsValueType&&(!Collections.FieldTypes.IsSystem(type)||Collections.RowSamples.IsTuple(type));
    private static bool IsInlineArray(Type type)=>type.IsDefined(typeof(InlineArrayAttribute),false);
    private static bool IsFixedBuffer(FieldInfo field)=>field.IsDefined(typeof(FixedBufferAttribute),false);
    internal static bool IsAnonymous(Type type)=>type.IsDefined(typeof(CompilerGeneratedAttribute),false)&&type.Name.Contains("AnonymousType",StringComparison.Ordinal);
    /// <summary>宣言した順の列。列の番号は、この順に1から数える。名前は保存に使わないので、改名しても読める。</summary>
    private MemberInfo[] GetMembers(Type type){
        if(this.members.TryGetValue(type,out var result)){return result;}
        if(IsAnonymous(type)){result=type.GetProperties(BindingFlags.Public|BindingFlags.Instance).OrderBy(static p=>p.MetadataToken).Cast<MemberInfo>().ToArray();}
        else{result=Collections.RowSamples.Fields(type).Cast<MemberInfo>().ToArray();}
        this.members[type]=result;
        return result;
    }
    private static Type MemberType(MemberInfo member){
        if(member is PropertyInfo property){return property.PropertyType;}
        return((FieldInfo)member).FieldType;
    }
    private static object? MemberValue(MemberInfo member,object instance){
        if(member is PropertyInfo property){return property.GetValue(instance);}
        return((FieldInfo)member).GetValue(instance);
    }
    internal void Write(Type type,object? value,ref Encoder writer){
        if(this.registered.TryGetValue(type,out var custom)){custom.Write(value,ref writer);return;}
        if(value is null){writer.Byte(0);return;}
        writer.Byte(1);
        var nullable=Nullable.GetUnderlyingType(type);
        if(nullable is not null){this.Write(nullable,value,ref writer);return;}
        if(type.IsEnum){this.Write(Enum.GetUnderlyingType(type),Convert.ChangeType(value,Enum.GetUnderlyingType(type),System.Globalization.CultureInfo.InvariantCulture),ref writer);return;}
        if(type==typeof(Guid)){
            Span<byte> bytes=stackalloc byte[16];((Guid)value).TryWriteBytes(bytes);writer.Bytes(bytes);return;
        }
        switch(Type.GetTypeCode(type)){
            case TypeCode.Boolean:if((bool)value){writer.Byte(1);}else{writer.Byte(0);}return;
            case TypeCode.Byte:writer.Byte((byte)value);return;
            case TypeCode.SByte:writer.Byte(unchecked((byte)(sbyte)value));return;
            case TypeCode.Int16:writer.Int16((short)value);return;
            case TypeCode.UInt16:writer.Int16(unchecked((short)(ushort)value));return;
            case TypeCode.Char:writer.Int16(unchecked((short)(char)value));return;
            case TypeCode.Int32:writer.Int32((int)value);return;
            case TypeCode.UInt32:writer.Int32(unchecked((int)(uint)value));return;
            case TypeCode.Int64:writer.Int64((long)value);return;
            case TypeCode.UInt64:writer.Int64(unchecked((long)(ulong)value));return;
            case TypeCode.Single:writer.Int32(BitConverter.SingleToInt32Bits((float)value));return;
            case TypeCode.Double:writer.Int64(BitConverter.DoubleToInt64Bits((double)value));return;
            case TypeCode.Decimal:
                Span<int> parts=stackalloc int[4];decimal.GetBits((decimal)value,parts);
                foreach(var part in parts){writer.Int32(part);}return;
            case TypeCode.DateTime:var date=(DateTime)value;writer.Int64(date.Ticks);writer.Byte((byte)date.Kind);return;
            case TypeCode.String:writer.String((string)value);return;
        }
        switch(value){
            case DateTimeOffset time:writer.Int64(time.UtcTicks);writer.Int16((short)time.TotalOffsetMinutes);return;
            case DateOnly day:writer.Int32(day.DayNumber);return;
            case TimeOnly time:writer.Int64(time.Ticks);return;
            case TimeSpan span:writer.Int64(span.Ticks);return;
            case Half number:writer.Int16(BitConverter.HalfToInt16Bits(number));return;
            case Int128 number:writer.Int128(unchecked((UInt128)number));return;
            case UInt128 number:writer.Int128(number);return;
        }
        if(type.IsArray){
            var array=(Array)value;
            writer.Int32(array.Length);
            if(type==typeof(byte[])&&!this.registered.ContainsKey(typeof(byte))){
                WriteDefaultByteArray((byte[])value,ref writer);
                return;
            }
            Elements.Of(type.GetElementType()!).Write(this,array,ref writer);
            return;
        }
        if(RuntimeFeature.IsDynamicCodeSupported){
            this.fieldWriters.GetOrAdd(type,static (owner,registry)=>registry.BuildFieldWriter(owner),this)(this,value,ref writer);
            return;
        }
        foreach(var member in this.GetMembers(type)){this.Write(MemberType(member),MemberValue(member,value),ref writer);}
    }
    internal object? Read(Type type,ref Decoder reader){
        if(this.registered.TryGetValue(type,out var custom)){return custom.Read(ref reader);}
        var present=reader.Byte();
        if(present==0){
            if(type.IsValueType&&Nullable.GetUnderlyingType(type) is null){throw new InvalidDataException("Null encoded for a value type.");}
            return null;
        }
        if(present!=1){throw new InvalidDataException("Invalid value marker.");}
        var nullable=Nullable.GetUnderlyingType(type);
        if(nullable is not null){return this.Read(nullable,ref reader);}
        if(type.IsEnum){return Enum.ToObject(type,this.Read(Enum.GetUnderlyingType(type),ref reader)!);}
        if(type==typeof(Guid)){return new Guid(reader.Bytes(16));}
        switch(Type.GetTypeCode(type)){
            case TypeCode.Boolean:
                var boolean=reader.Byte();if(boolean>1){throw new InvalidDataException("Invalid Boolean.");}return boolean==1;
            case TypeCode.Byte:return reader.Byte();
            case TypeCode.SByte:return unchecked((sbyte)reader.Byte());
            case TypeCode.Int16:return reader.Int16();
            case TypeCode.UInt16:return unchecked((ushort)reader.Int16());
            case TypeCode.Char:return unchecked((char)reader.Int16());
            case TypeCode.Int32:return reader.Int32();
            case TypeCode.UInt32:return unchecked((uint)reader.Int32());
            case TypeCode.Int64:return reader.Int64();
            case TypeCode.UInt64:return unchecked((ulong)reader.Int64());
            case TypeCode.Single:return BitConverter.Int32BitsToSingle(reader.Int32());
            case TypeCode.Double:return BitConverter.Int64BitsToDouble(reader.Int64());
            case TypeCode.Decimal:
                Span<int> parts=stackalloc int[4];for(var i=0;i<4;i++){parts[i]=reader.Int32();}return new decimal(parts);
            case TypeCode.DateTime:return new DateTime(reader.Int64(),(DateTimeKind)reader.Byte());
            case TypeCode.String:return reader.String();
        }
        if(type==typeof(DateTimeOffset)){return reader.DateTimeOffset();}
        if(type==typeof(DateOnly)){return reader.DateOnly();}
        if(type==typeof(TimeOnly)){return reader.TimeOnly();}
        if(type==typeof(TimeSpan)){return new TimeSpan(reader.Int64());}
        if(type==typeof(Half)){return BitConverter.Int16BitsToHalf(reader.Int16());}
        if(type==typeof(Int128)){return unchecked((Int128)reader.UInt128());}
        if(type==typeof(UInt128)){return reader.UInt128();}
        if(type.IsArray){
            var count=reader.Int32();
            if(count<0||count>reader.Remaining){throw new InvalidDataException("Invalid array length.");}
            if(type==typeof(byte[])&&!this.registered.ContainsKey(typeof(byte))){
                return ReadDefaultByteArray(count,ref reader);
            }
            return Elements.Of(type.GetElementType()!).Read(this,count,ref reader);
        }
        if(RuntimeFeature.IsDynamicCodeSupported&&this.fieldReaders.TryGetValue(type,out var cachedReader)){
            return this.ReadFields(type,cachedReader,ref reader);
        }
        var members=this.GetMembers(type);
        if(IsAnonymous(type)){
            var arguments=new object?[members.Length];
            for(var i=0;i<members.Length;i++){arguments[i]=this.Read(MemberType(members[i]),ref reader);}
            return Activator.CreateInstance(type,arguments);
        }
        if(RuntimeFeature.IsDynamicCodeSupported){
            var readFields=this.fieldReaders.GetOrAdd(type,static (owner,state)=>state.Registry.BuildFieldReader(owner,state.Members),(Registry:this,Members:members));
            return this.ReadFields(type,readFields,ref reader);
        }
        var value=Activator.CreateInstance(type)!;
        foreach(var member in members){((FieldInfo)member).SetValue(value,this.Read(MemberType(member),ref reader));}
        return value;
    }

    private object ReadFields(Type type,CanonicalFieldReader readFields,ref Decoder reader){
        var value=Activator.CreateInstance(type)!;
        readFields(this,value,ref reader);
        return value;
    }

    private static void WriteDefaultByteArray(byte[] value,ref Encoder writer){
        // Canonical V1 の各要素のマーカーと値を維持し、長さ計算では要素を読み取らない。
        var encoded=writer.Reserve(checked(value.Length*2));
        if(writer.Counting){return;}
        for(var index=0;index<value.Length;index++){
            encoded[index*2]=1;
            encoded[index*2+1]=value[index];
        }
    }

    private static byte[] ReadDefaultByteArray(int count,ref Decoder reader){
        // Canonical V1 stores one presence byte plus one value byte for each byte element.
        if(count>reader.Remaining/2){throw new InvalidDataException("Invalid array length.");}
        var encoded=reader.Bytes(count*2);
        var result=new byte[count];
        for(var index=0;index<result.Length;index++){
            var marker=encoded[index*2];
            if(marker!=1){
                throw new InvalidDataException(marker==0?"Null encoded for a value type.":"Invalid value marker.");
            }
            result[index]=encoded[index*2+1];
        }
        return result;
    }

    private delegate T CanonicalValueReader<T>(CodecRegistry registry,ref Decoder reader);
    private delegate void CanonicalFieldReader(CodecRegistry registry,object value,ref Decoder reader);
    private delegate void CanonicalValueWriter<T>(CodecRegistry registry,ref T value,ref Encoder writer);
    private delegate void CanonicalFieldWriter(CodecRegistry registry,object value,ref Encoder writer);

    // 配列の要素。要素の型ごとに1回だけ作る。
    private abstract class Elements{
        private static readonly ConditionalWeakTable<Type,Elements> Known=new();
        internal static Elements Of(Type element)=>Known.GetValue(element,static type=>(Elements)Activator.CreateInstance(typeof(Elements<>).MakeGenericType(type))!);
        internal abstract void Write(CodecRegistry registry,Array array,ref Encoder writer);
        internal abstract Array Read(CodecRegistry registry,int count,ref Decoder reader);
    }
    private sealed class Elements<T>:Elements{
        internal override void Write(CodecRegistry registry,Array array,ref Encoder writer){foreach(var item in (T[])array){registry.Write(typeof(T),item,ref writer);}}
        internal override Array Read(CodecRegistry registry,int count,ref Decoder reader){
            var array=new T[count];
            for(var i=0;i<count;i++){array[i]=registry.ReadField<T>(ref reader);}
            return array;
        }
    }

    // ---- 書く側。読む側と同じく、型ごとに1回だけ処理を組み立てる。書くバイトは Write と同じ。 ----
    private CanonicalValueWriter<T>? PrepareValueWriter<T>(){
        var type=typeof(T);
        if(!RuntimeFeature.IsDynamicCodeSupported||!this.WritesFieldsInPlace(type)){return null;}
        var method=new DynamicMethod("WriteCanonicalValue",typeof(void),
            [typeof(CodecRegistry),type.MakeByRefType(),typeof(Encoder).MakeByRefType()],typeof(CodecRegistry).Module,true);
        var il=method.GetILGenerator();
        EmitWriteMarker(il);
        this.EmitWriteFields(il,type,()=>il.Emit(OpCodes.Ldarg_1));
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<CanonicalValueWriter<T>>();
    }
    private CanonicalFieldWriter BuildFieldWriter(Type owner){
        var method=new DynamicMethod("WriteCanonicalFields",typeof(void),
            [typeof(CodecRegistry),typeof(object),typeof(Encoder).MakeByRefType()],typeof(CodecRegistry).Module,true);
        var il=method.GetILGenerator();
        this.EmitWriteFields(il,owner,()=>{
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(owner.IsValueType?OpCodes.Unbox:OpCodes.Castclass,owner);
        });
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<CanonicalFieldWriter>();
    }
    private bool WritesFieldsInPlace(Type type)=>
        type.IsValueType&&!type.IsEnum&&!IsScalar(type)&&Nullable.GetUnderlyingType(type) is null&&!this.registered.ContainsKey(type);
    private void EmitWriteFields(ILGenerator il,Type type,Action loadOwner){
        foreach(var member in this.GetMembers(type)){
            if(member is FieldInfo nested&&this.WritesFieldsInPlace(nested.FieldType)){
                EmitWriteMarker(il);
                this.EmitWriteFields(il,nested.FieldType,()=>{loadOwner();il.Emit(OpCodes.Ldflda,nested);});
                continue;
            }
            var column=MemberType(member);
            var (method,argument)=this.ResolveFieldWriter(column);
            if(column.IsEnum&&argument!=column){EmitWriteMarker(il);}
            if(!method.IsStatic){il.Emit(OpCodes.Ldarg_0);}
            loadOwner();
            if(member is FieldInfo field){il.Emit(OpCodes.Ldfld,field);}
            else{il.Emit(OpCodes.Callvirt,((PropertyInfo)member).GetMethod!);}
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call,method);
        }
    }
    private static void EmitWriteMarker(ILGenerator il){
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call,typeof(Encoder).GetMethod(nameof(Encoder.Byte))!);
    }
    private (MethodInfo Method,Type Argument) ResolveFieldWriter(Type column){
        var method=nameof(WriteField);
        var type=column;
        if(!this.registered.ContainsKey(column)){
            var inner=column.IsEnum?Enum.GetUnderlyingType(column):Nullable.GetUnderlyingType(column);
            if(inner is null){
                if(IsScalar(column)&&column!=typeof(string)){method=nameof(WriteScalarField);}
            }else if(!this.registered.ContainsKey(inner)&&!inner.IsEnum&&IsScalar(inner)){
                method=column.IsEnum?nameof(WriteScalarField):nameof(WriteNullableScalarField);
                type=inner;
            }
        }
        return (typeof(CodecRegistry).GetMethod(method,BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(type),type);
    }
    private void WriteField<T>(T value,ref Encoder writer)=>this.Write(typeof(T),value,ref writer);
    private static void WriteNullableScalarField<T>(T? value,ref Encoder writer) where T:struct{
        if(value is not{} present){writer.Byte(0);return;}
        writer.Byte(1);
        WriteScalarField(present,ref writer);
    }
    private static void WriteScalarField<T>(T value,ref Encoder writer) where T:struct{
        writer.Byte(1);
        if(typeof(T)==typeof(bool)){writer.Byte((byte)(Unsafe.As<T,bool>(ref value)?1:0));}
        else if(typeof(T)==typeof(byte)||typeof(T)==typeof(sbyte)){writer.Byte(Unsafe.As<T,byte>(ref value));}
        else if(typeof(T)==typeof(short)||typeof(T)==typeof(ushort)||typeof(T)==typeof(char)||typeof(T)==typeof(Half)){writer.Int16(Unsafe.As<T,short>(ref value));}
        else if(typeof(T)==typeof(int)||typeof(T)==typeof(uint)||typeof(T)==typeof(float)){writer.Int32(Unsafe.As<T,int>(ref value));}
        else if(typeof(T)==typeof(long)||typeof(T)==typeof(ulong)||typeof(T)==typeof(double)){writer.Int64(Unsafe.As<T,long>(ref value));}
        else if(typeof(T)==typeof(Guid)){
            Span<byte> bytes=stackalloc byte[16];Unsafe.As<T,Guid>(ref value).TryWriteBytes(bytes);writer.Bytes(bytes);
        }else if(typeof(T)==typeof(decimal)){
            Span<int> parts=stackalloc int[4];decimal.GetBits(Unsafe.As<T,decimal>(ref value),parts);
            foreach(var part in parts){writer.Int32(part);}
        }else if(typeof(T)==typeof(DateTime)){var date=Unsafe.As<T,DateTime>(ref value);writer.Int64(date.Ticks);writer.Byte((byte)date.Kind);}
        else if(typeof(T)==typeof(DateTimeOffset)){var time=Unsafe.As<T,DateTimeOffset>(ref value);writer.Int64(time.UtcTicks);writer.Int16((short)time.TotalOffsetMinutes);}
        else if(typeof(T)==typeof(DateOnly)){writer.Int32(Unsafe.As<T,DateOnly>(ref value).DayNumber);}
        else if(typeof(T)==typeof(TimeOnly)){writer.Int64(Unsafe.As<T,TimeOnly>(ref value).Ticks);}
        else if(typeof(T)==typeof(TimeSpan)){writer.Int64(Unsafe.As<T,TimeSpan>(ref value).Ticks);}
        else if(typeof(T)==typeof(Int128)||typeof(T)==typeof(UInt128)){writer.Int128(Unsafe.As<T,UInt128>(ref value));}
        else{throw new global::System.Diagnostics.UnreachableException();}
    }

    private CanonicalValueReader<T>? PrepareValueReader<T>(){
        var type=typeof(T);
        if(!RuntimeFeature.IsDynamicCodeSupported||!this.CanBuildValueReader(type)){
            return null;
        }
        // 明示コンストラクターを持たない値型は、ボックスを介さず既定値のフィールドへ復号できる。
        var method=new DynamicMethod("ReadCanonicalValue",type,
            [typeof(CodecRegistry),typeof(Decoder).MakeByRefType()],typeof(CodecRegistry).Module,true);
        var il=method.GetILGenerator();
        this.EmitReadValue(il,type,1);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<CanonicalValueReader<T>>();
    }

    private bool CanBuildValueReader(Type type)=>
        type.IsValueType&&!type.IsEnum&&!IsScalar(type)
        &&Nullable.GetUnderlyingType(type) is null&&!this.registered.ContainsKey(type)
        &&type.GetConstructor(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,Type.EmptyTypes,null) is null;

    private void EmitReadValue(ILGenerator il,Type type,short reader){
        var value=il.DeclareLocal(type);
        il.Emit(OpCodes.Ldloca,value);
        il.Emit(OpCodes.Initobj,type);
        foreach(var member in this.GetMembers(type)){
            var field=(FieldInfo)member;
            il.Emit(OpCodes.Ldloca,value);
            this.EmitReadField(il,field.FieldType,reader);
            il.Emit(OpCodes.Stfld,field);
        }
        il.Emit(OpCodes.Ldloc,value);
    }

    private static void ReadRequiredValueMarker(ref Decoder reader){
        var present=reader.Byte();
        if(present==0){throw new InvalidDataException("Null encoded for a value type.");}
        if(present!=1){throw new InvalidDataException("Invalid value marker.");}
    }

    private CanonicalFieldReader BuildFieldReader(Type owner,MemberInfo[] members){
        var method=new DynamicMethod("ReadCanonicalFields",typeof(void),
            [typeof(CodecRegistry),typeof(object),typeof(Decoder).MakeByRefType()],typeof(CodecRegistry).Module,true);
        var il=method.GetILGenerator();
        foreach(var member in members){
            var field=(FieldInfo)member;
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(owner.IsValueType?OpCodes.Unbox:OpCodes.Castclass,owner);
            this.EmitReadField(il,field.FieldType,2);
            il.Emit(OpCodes.Stfld,field);
        }
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<CanonicalFieldReader>();
    }

    private MethodInfo ResolveFieldReader(Type fieldType){
        var method=nameof(ReadField);
        var type=fieldType;
        if(!this.registered.ContainsKey(fieldType)){
            var nullable=Nullable.GetUnderlyingType(fieldType);
            if(nullable is null){
                if(IsDirectScalar(fieldType)){
                    method=nameof(ReadScalarField);
                }
            }else if(!this.registered.ContainsKey(nullable)&&IsDirectScalar(nullable)){
                method=nameof(ReadNullableScalarField);
                type=nullable;
            }
        }
        return typeof(CodecRegistry).GetMethod(method,BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic)!
            .MakeGenericMethod(type);
    }

    private void EmitReadField(ILGenerator il,Type fieldType,short reader){
        // プロパティを保存する型は、従来どおり引数を読んでコンストラクターを呼ぶ。
        if(this.CanBuildValueReader(fieldType)&&!IsAnonymous(fieldType)){
            il.Emit(OpCodes.Ldarg,reader);
            il.Emit(OpCodes.Call,typeof(CodecRegistry).GetMethod(nameof(ReadRequiredValueMarker),BindingFlags.Static|BindingFlags.NonPublic)!);
            this.EmitReadValue(il,fieldType,reader);
            return;
        }
        var read=this.ResolveFieldReader(fieldType);
        if(!read.IsStatic){
            il.Emit(OpCodes.Ldarg_0);
        }
        il.Emit(OpCodes.Ldarg,reader);
        il.Emit(OpCodes.Call,read);
    }

    private static bool IsDirectScalar(Type type)=>
        type==typeof(byte)||type==typeof(short)||type==typeof(int)||type==typeof(long)||
        type==typeof(float)||type==typeof(double)||type==typeof(decimal)||type==typeof(DateTime)||IsDecided(type);

    private static T? ReadNullableScalarField<T>(ref Decoder reader) where T:struct{
        var marker=reader.Byte();
        if(marker==0){return null;}
        if(marker!=1){throw new InvalidDataException("Invalid value marker.");}
        return ReadScalarField<T>(ref reader);
    }

    private static T ReadScalarField<T>(ref Decoder reader) where T:struct{
        var marker=reader.Byte();
        if(marker==0){throw new InvalidDataException("Null encoded for a value type.");}
        if(marker!=1){throw new InvalidDataException("Invalid value marker.");}
        if(typeof(T)==typeof(byte)){
            var value=reader.Byte();
            return Unsafe.As<byte,T>(ref value);
        }
        if(typeof(T)==typeof(short)){
            var value=reader.Int16();
            return Unsafe.As<short,T>(ref value);
        }
        if(typeof(T)==typeof(int)){
            var value=reader.Int32();
            return Unsafe.As<int,T>(ref value);
        }
        if(typeof(T)==typeof(long)){
            var value=reader.Int64();
            return Unsafe.As<long,T>(ref value);
        }
        if(typeof(T)==typeof(float)){
            var value=BitConverter.Int32BitsToSingle(reader.Int32());
            return Unsafe.As<float,T>(ref value);
        }
        if(typeof(T)==typeof(double)){
            var value=BitConverter.Int64BitsToDouble(reader.Int64());
            return Unsafe.As<double,T>(ref value);
        }
        if(typeof(T)==typeof(decimal)){
            Span<int> parts=stackalloc int[4];
            for(var i=0;i<parts.Length;i++){parts[i]=reader.Int32();}
            var value=new decimal(parts);
            return Unsafe.As<decimal,T>(ref value);
        }
        if(typeof(T)==typeof(DateTime)){
            var value=new DateTime(reader.Int64(),(DateTimeKind)reader.Byte());
            return Unsafe.As<DateTime,T>(ref value);
        }
        if(typeof(T)==typeof(DateTimeOffset)){
            var value=reader.DateTimeOffset();
            return Unsafe.As<DateTimeOffset,T>(ref value);
        }
        if(typeof(T)==typeof(DateOnly)){
            var value=reader.DateOnly();
            return Unsafe.As<DateOnly,T>(ref value);
        }
        if(typeof(T)==typeof(TimeOnly)){
            var value=reader.TimeOnly();
            return Unsafe.As<TimeOnly,T>(ref value);
        }
        if(typeof(T)==typeof(TimeSpan)){
            var value=new TimeSpan(reader.Int64());
            return Unsafe.As<TimeSpan,T>(ref value);
        }
        if(typeof(T)==typeof(Half)){
            var value=BitConverter.Int16BitsToHalf(reader.Int16());
            return Unsafe.As<Half,T>(ref value);
        }
        if(typeof(T)==typeof(Int128)||typeof(T)==typeof(UInt128)){
            var value=reader.UInt128();
            return Unsafe.As<UInt128,T>(ref value);
        }
        throw new global::System.Diagnostics.UnreachableException();
    }

    // 既存の値マーカー、NULL、列挙型、codecを通しながら、フィールド設定だけを型付きにする。
    private T ReadField<T>(ref Decoder reader)=>(T)this.Read(typeof(T),ref reader)!;

    private abstract class RegisteredCodec{
        public abstract string FormatId{get;}
        public abstract void Write(object? value,ref Encoder writer);
        public abstract object? Read(ref Decoder reader);
    }
    private sealed class RegisteredCodec<T>(global::Seamless.Execution.Codecs.IAdapter<T> codec):RegisteredCodec{
        private readonly global::Seamless.Execution.Codecs.IAdapter<T> codec=codec;
        public override string FormatId=>this.codec.FormatId;
        public override void Write(object? value,ref Encoder writer){
            var typed=(T)value!;
            var length=this.codec.GetEncodedLength(typed);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            writer.Int32(length);
            var target=writer.Reserve(length);
            if(!writer.Counting){this.codec.Encode(typed,target);}
        }
        public override object? Read(ref Decoder reader)=>this.codec.Decode(reader.Bytes(reader.Int32()));
    }
    private static class SharedCodec<T>{
        internal static Tuple<byte[],CanonicalValueReader<T>?,CanonicalValueWriter<T>?>? Parts;
    }
    private sealed class CanonicalCodec<T>(CodecRegistry registry,byte[] header,CanonicalValueReader<T>? reader,CanonicalValueWriter<T>? writer):global::Seamless.Execution.Codecs.IAdapter<T>{
        internal CanonicalCodec(CodecRegistry registry,byte[] header):this(registry,header,registry.PrepareValueReader<T>(),registry.PrepareValueWriter<T>()){}
        private readonly CodecRegistry registry=registry;
        private readonly byte[] header=header;
        private readonly CanonicalValueReader<T>? unboxedRoot=reader;
        private readonly CanonicalValueWriter<T>? unboxedWriter=writer;
        private void Write(T value,ref Encoder writer){
            writer.Bytes(this.header);
            if(this.unboxedWriter is{} write){write(this.registry,ref value,ref writer);}
            else{this.registry.Write(typeof(T),value,ref writer);}
        }
        public string FormatId=>CanonicalFormat+":"+Convert.ToHexString(this.header);
        public int GetEncodedLength(T value){
            var writer=new Encoder(default,true);
            this.Write(value,ref writer);
            return writer.Position;
        }
        public void Encode(T value,Span<byte> destination){
            var writer=new Encoder(destination,false);
            this.Write(value,ref writer);
            if(writer.Position!=destination.Length){throw new InvalidDataException("Destination length does not match the codec length.");}
        }
        public T Decode(ReadOnlySpan<byte> source){
            var reader=new Decoder(source);
            if(!reader.Bytes(this.header.Length).SequenceEqual(this.header)){throw new InvalidDataException("Codec type or format version does not match.");}
            T value;
            if(this.unboxedRoot is{} read){
                var present=reader.Byte();
                if(present==0){throw new InvalidDataException("Null encoded for a value type.");}
                if(present!=1){throw new InvalidDataException("Invalid value marker.");}
                value=read(this.registry,ref reader);
            }else{
                value=(T)this.registry.Read(typeof(T),ref reader)!;
            }
            if(reader.Remaining!=0){throw new InvalidDataException("Trailing codec data.");}
            return value;
        }
    }
    internal ref struct Encoder(Span<byte> destination,bool counting){
        private Span<byte> destination=destination;
        public readonly bool Counting=counting;
        public int Position{get;private set;}
        public Span<byte> Reserve(int length){
            var offset=this.Position;
            this.Position=checked(this.Position+length);
            if(this.Counting){return default;}
            return this.destination.Slice(offset,length);
        }
        public void Byte(byte value){var target=this.Reserve(1);if(!this.Counting){target[0]=value;}}
        public void Int16(short value){var target=this.Reserve(2);if(!this.Counting){BinaryPrimitives.WriteInt16LittleEndian(target,value);}}
        public void Int32(int value){var target=this.Reserve(4);if(!this.Counting){BinaryPrimitives.WriteInt32LittleEndian(target,value);}}
        public void Int64(long value){var target=this.Reserve(8);if(!this.Counting){BinaryPrimitives.WriteInt64LittleEndian(target,value);}}
        /// <summary>下の8バイト、上の8バイトの順。</summary>
        public void Int128(UInt128 value){this.Int64(unchecked((long)(ulong)value));this.Int64(unchecked((long)(ulong)(value>>64)));}
        public void Bytes(scoped ReadOnlySpan<byte> value){var target=this.Reserve(value.Length);if(!this.Counting){value.CopyTo(target);}}
        public void String(string value){
            this.Int32(value.Length);
            foreach(var character in value){this.Int16(unchecked((short)character));}
        }
    }
    internal ref struct Decoder(ReadOnlySpan<byte> source){
        private ReadOnlySpan<byte> source=source;
        public readonly int Remaining=>this.source.Length;
        public ReadOnlySpan<byte> Bytes(int count){
            if(count<0||count>this.source.Length){throw new InvalidDataException("Truncated codec data.");}
            var value=this.source[..count];this.source=this.source[count..];return value;
        }
        public byte Byte()=>this.Bytes(1)[0];
        public short Int16()=>BinaryPrimitives.ReadInt16LittleEndian(this.Bytes(2));
        public int Int32()=>BinaryPrimitives.ReadInt32LittleEndian(this.Bytes(4));
        public long Int64()=>BinaryPrimitives.ReadInt64LittleEndian(this.Bytes(8));
        /// <summary>世界標準時の時刻と、時差の分。</summary>
        public DateTimeOffset DateTimeOffset(){
            var ticks=this.Int64();
            var minutes=this.Int16();
            var local=ticks+minutes*TimeSpan.TicksPerMinute;
            if(ticks<0||ticks>DateTime.MaxValue.Ticks||minutes<-14*60||minutes>14*60||local<0||local>DateTime.MaxValue.Ticks){throw new InvalidDataException("Invalid date and offset.");}
            return new(local,TimeSpan.FromMinutes(minutes));
        }
        public DateOnly DateOnly(){
            var day=this.Int32();
            if(day<0||day>global::System.DateOnly.MaxValue.DayNumber){throw new InvalidDataException("Invalid date.");}
            return global::System.DateOnly.FromDayNumber(day);
        }
        public TimeOnly TimeOnly(){
            var ticks=this.Int64();
            if(ticks<0||ticks>global::System.TimeOnly.MaxValue.Ticks){throw new InvalidDataException("Invalid time.");}
            return new(ticks);
        }
        public UInt128 UInt128(){
            var low=unchecked((ulong)this.Int64());
            return new(unchecked((ulong)this.Int64()),low);
        }
        public string String(){
            var count=this.Int32();
            if(count<0||count>this.Remaining/2){throw new InvalidDataException("Invalid string length.");}
            var bytes=this.Bytes(count*2);
            if(BitConverter.IsLittleEndian){return new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte,char>(bytes));}
            var characters=new char[count];
            for(var i=0;i<count;i++){characters[i]=(char)BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(i*2,2));}
            return new string(characters);
        }
    }
}
