using System.ComponentModel;
using System.Globalization;
using System.Linq.Expressions;
using Microsoft.SqlServer.Types;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlServer.Types;

namespace Seamless.Database;

/// <summary>
/// SQL の処理系と外の DB が渡す値を、列の型の値へ変える。渡す側の型は相手が決めるので、値は object で受け取り、ここで型付きにする。
/// null は、その型の既定値になる。NULL を許すかは、呼ぶ前に列の定義で確かめる。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlRowValues{
    private static CultureInfo Culture=>CultureInfo.InvariantCulture;

    public static bool ToBoolean(object? value)=>value switch{null=>default,bool same=>same,_=>global::System.Convert.ToBoolean(value,Culture)};
    public static char ToChar(object? value)=>value switch{null=>default,char same=>same,_=>global::System.Convert.ToChar(value,Culture)};
    public static sbyte ToSByte(object? value)=>value switch{null=>default,sbyte same=>same,_=>global::System.Convert.ToSByte(value,Culture)};
    public static byte ToByte(object? value)=>value switch{null=>default,byte same=>same,_=>global::System.Convert.ToByte(value,Culture)};
    public static short ToInt16(object? value)=>value switch{null=>default,short same=>same,_=>global::System.Convert.ToInt16(value,Culture)};
    public static ushort ToUInt16(object? value)=>value switch{null=>default,ushort same=>same,_=>global::System.Convert.ToUInt16(value,Culture)};
    public static int ToInt32(object? value)=>value switch{null=>default,int same=>same,_=>global::System.Convert.ToInt32(value,Culture)};
    public static uint ToUInt32(object? value)=>value switch{null=>default,uint same=>same,_=>global::System.Convert.ToUInt32(value,Culture)};
    public static long ToInt64(object? value)=>value switch{null=>default,long same=>same,_=>global::System.Convert.ToInt64(value,Culture)};
    public static ulong ToUInt64(object? value)=>value switch{null=>default,ulong same=>same,_=>global::System.Convert.ToUInt64(value,Culture)};
    public static float ToSingle(object? value)=>value switch{null=>default,float same=>same,_=>global::System.Convert.ToSingle(value,Culture)};
    public static double ToDouble(object? value)=>value switch{null=>default,double same=>same,_=>global::System.Convert.ToDouble(value,Culture)};
    public static decimal ToDecimal(object? value)=>value switch{null=>default,decimal same=>same,_=>global::System.Convert.ToDecimal(value,Culture)};
    public static DateTime ToDateTime(object? value)=>value switch{null=>default,DateTime same=>same,_=>global::System.Convert.ToDateTime(value,Culture)};
    public static DateOnly ToDateOnly(object? value)=>value is DateTime date?DateOnly.FromDateTime(date):Same<DateOnly>(value);
    public static TimeOnly ToTimeOnly(object? value)=>value is TimeSpan time?TimeOnly.FromTimeSpan(time):Same<TimeOnly>(value);
    public static Guid ToGuid(object? value)=>value is string text?Guid.Parse(text):Same<Guid>(value);
    public static Bit ToBit(object? value)=>value switch{null=>default,Bit same=>same,_=>new(global::System.Convert.ToInt32(value,Culture))};
    public static Money ToMoney(object? value)=>value switch{null=>default,Money same=>same,_=>new(ToDecimal(value))};
    public static SmallMoney ToSmallMoney(object? value)=>value switch{null=>default,SmallMoney same=>same,_=>new(ToDecimal(value))};
    public static FixedDecimal<T> ToFixedDecimal<T>(object? value) where T:struct,IFixedDecimalFormat=>
        value switch{null=>default,FixedDecimal<T> same=>same,_=>new(ToDecimal(value))};
    public static SqlXmlValue ToXml(object? value)=>value is string text?new(text):Same<SqlXmlValue>(value);
    public static SqlHierarchyId ToHierarchyId(object? value)=>value is byte[] bytes?SqlHierarchyFunctions.Read(bytes):Same<SqlHierarchyId>(value);
    public static SqlGeometry ToGeometry(object? value)=>value is byte[] bytes?SqlServerUdtBinary.Geometry(bytes)!:Same<SqlGeometry>(value);
    public static SqlGeography ToGeography(object? value)=>value is byte[] bytes?SqlServerUdtBinary.Geography(bytes)!:Same<SqlGeography>(value);
    /// <summary>SQL に対応する形がない型。同じ型の値だけを受ける。</summary>
    public static T Same<T>(object? value)=>value switch{null=>default!,T same=>same,_=>(T)global::System.Convert.ChangeType(value,typeof(T),Culture)};

    /// <summary>生成したコードがない行の列。変え方は型ごとに1回だけ選ぶ。</summary>
    internal static T Convert<T>(object? value)=>value is null?default!:value is T same?same:Conversion<T>.Run(value);

    private static readonly global::System.Reflection.MethodInfo ConvertTo=typeof(SqlRowValues).GetMethods(global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)
        .Single(static method=>method.Name==nameof(Convert)&&method.IsGenericMethodDefinition);
    /// <summary>列の型を実行時に知る所(試験の取り込み元など)で使う。</summary>
    internal static object Convert(object value,Type type)=>type.IsInstanceOfType(value)?value:CompiledCall.Invoke(Methods.GetValue(type,static item=>ConvertTo.MakeGenericMethod(item)),null,value)!;
    private static readonly global::System.Runtime.CompilerServices.ConditionalWeakTable<Type,global::System.Reflection.MethodInfo> Methods=new();

    private static class Conversion<T>{
        internal static readonly Func<object,T> Run=Select();
        private static Func<object,T> Select(){
            var type=Nullable.GetUnderlyingType(typeof(T))??typeof(T);
            Delegate? run=type==typeof(bool)?Of(ToBoolean):type==typeof(char)?Of(ToChar):type==typeof(sbyte)?Of(ToSByte):type==typeof(byte)?Of(ToByte)
                :type==typeof(short)?Of(ToInt16):type==typeof(ushort)?Of(ToUInt16):type==typeof(int)?Of(ToInt32):type==typeof(uint)?Of(ToUInt32)
                :type==typeof(long)?Of(ToInt64):type==typeof(ulong)?Of(ToUInt64):type==typeof(float)?Of(ToSingle):type==typeof(double)?Of(ToDouble)
                :type==typeof(decimal)?Of(ToDecimal):type==typeof(DateTime)?Of(ToDateTime):type==typeof(DateOnly)?Of(ToDateOnly):type==typeof(TimeOnly)?Of(ToTimeOnly)
                :type==typeof(Guid)?Of(ToGuid):type==typeof(Bit)?Of(ToBit):type==typeof(Money)?Of(ToMoney):type==typeof(SmallMoney)?Of(ToSmallMoney)
                :type==typeof(SqlXmlValue)?Of(ToXml):type==typeof(SqlHierarchyId)?Of(ToHierarchyId)
                :type==typeof(SqlGeometry)?(Func<object,SqlGeometry>)ToGeometry:type==typeof(SqlGeography)?(Func<object,SqlGeography>)ToGeography:null;
            if(run is Func<object,T> direct){return direct;}
            if(run is not null){return (Func<object,T>)run;}
            if(FixedDecimal.IsType(type)){
                var value=Expression.Parameter(typeof(object));
                return Expression.Lambda<Func<object,T>>(Expression.Convert(Expression.Call(typeof(SqlRowValues),nameof(ToFixedDecimal),type.GetGenericArguments(),value),typeof(T)),value).Compile();
            }
            if(SchemaXml.Binding(type) is not null){return value=>value is string text?(T)SchemaXml.Parse(type,text):Same<T>(value);}
            return Same<T>;
        }
        // NULL を許す列は Nullable の値を返す形にする。
        private static Delegate Of<TValue>(Func<object?,TValue> convert) where TValue:struct=>
            typeof(T)==typeof(TValue?)?(Func<object,TValue?>)(value=>convert(value)):(Func<object,TValue>)(value=>convert(value));
    }
}
