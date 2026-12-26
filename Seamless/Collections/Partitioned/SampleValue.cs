using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 利用者の計算を試すための値。どんなバイトの並びでも正しい型（整数、小数、<see cref="Guid"/>、列挙型など）は、呼ぶ側が印のバイトで埋める。
/// ここでは、正しいバイトの並びが決まっている型に、その型として正しい値を入れる。壊れた decimal を足すと、例外にならずにプロセスごと落ちる。
/// </summary>
/// <param name="Type"><see cref="Nullable{T}"/> の型なら、値があるかどうかの印。</param>
/// <param name="At">列の先頭からの場所。</param>
internal readonly record struct SampleValue(Type Type,int At){
    /// <summary>true と false の2つの値だけを持つ型か。</summary>
    internal bool IsFlag=>this.Type==typeof(bool)||IsSql(this.Type)&&IsSqlFlag(this.Type);
    /// <summary>参照を含まない型の中の、正しいバイトの並びが決まっている場所。利用者が作った構造体は、中の列まで開く。</summary>
    internal static SampleValue[] Of(Type type){
        var found=new List<SampleValue>();
        Collect(type,0,found);
        return found.ToArray();
    }
    private static void Collect(Type type,int at,List<SampleValue> found){
        if(IsRestricted(type)){
            found.Add(new(type,at));
            return;
        }else if(type.IsPrimitive||type.IsEnum||type.IsPointer||type.IsFunctionPointer){
            return;
        }else{
        }
        var isNullable=Nullable.GetUnderlyingType(type) is not null;
        foreach(var (field,place) in FieldTypes.Fields(type)){
            if(isNullable&&field.FieldType==typeof(bool)&&field.Name=="hasValue"){
                found.Add(new(typeof(Nullable<>),at+place));
            }else if(field.GetCustomAttribute<FixedBufferAttribute>() is {} buffer){
                if(buffer.ElementType==typeof(bool)){
                    for(var i=0;i<buffer.Length;i++){
                        found.Add(new(typeof(bool),at+place+i));
                    }
                }else{
                }
            }else{
                Collect(field.FieldType,at+place,found);
            }
        }
    }
    private static bool IsRestricted(Type type)=>type==typeof(bool)||type==typeof(decimal)||type==typeof(DateTime)||type==typeof(DateTimeOffset)||type==typeof(DateOnly)||type==typeof(TimeOnly)||type==typeof(Rune)||IsSql(type)&&IsRestrictedSql(type);
    /// <summary>SQL Server の型は別のアセンブリにあるので、名前で先に分け、使わない行では読み込まない。</summary>
    private static bool IsSql(Type type)=>type.Namespace=="System.Data.SqlTypes";
    private static bool IsSqlFlag(Type type)=>type==typeof(SqlBoolean);
    /// <summary>ほかの SQL Server の型は、中の列まで開けば正しい値になる。</summary>
    private static bool IsRestrictedSql(Type type)=>type==typeof(SqlBoolean)||type==typeof(SqlDecimal)||type==typeof(SqlDateTime);
    /// <summary>
    /// 印ごとに違う値を入れる。丸める計算、絶対値、時差や種類を変える計算で元の値と同じにならないように、
    /// 小数と日時には端数を付け、符号と種類は印の偶数と奇数で変える。
    /// </summary>
    /// <param name="column">列の先頭。</param>
    /// <param name="flags">bool の値を決める乱数。null なら全部 true。</param>
    internal void Write(ref byte column,byte mark,Random? flags){
        ref var place=ref Unsafe.Add(ref column,this.At);
        if(this.Type==typeof(Nullable<>)){
            Put(ref place,true);
        }else if(this.Type==typeof(bool)){
            Put(ref place,flags is null||flags.Next(2)!=0);
        }else if(this.Type==typeof(decimal)){
            Put(ref place,NumberOf(mark));
        }else if(this.Type==typeof(DateTime)){
            Put(ref place,TimeOf(mark));
        }else if(this.Type==typeof(DateTimeOffset)){
            Put(ref place,new DateTimeOffset(DateTime.SpecifyKind(TimeOf(mark),DateTimeKind.Unspecified),TimeSpan.FromMinutes((mark%53-26)*30)));
        }else if(this.Type==typeof(DateOnly)){
            Put(ref place,DateOnly.FromDateTime(TimeOf(mark)));
        }else if(this.Type==typeof(TimeOnly)){
            Put(ref place,TimeOnly.FromDateTime(TimeOf(mark)));
        }else if(this.Type==typeof(Rune)){
            // 偶数の印では大文字と小文字を入れ替える
            Put(ref place,new Rune((mark&127)^((~mark&1)<<5)));
        }else{
            WriteSql(this.Type,ref place,mark,flags);
        }
    }
    private static void WriteSql(Type type,ref byte place,byte mark,Random? flags){
        if(type==typeof(SqlBoolean)){
            Put(ref place,new SqlBoolean(flags is null||flags.Next(2)!=0));
        }else if(type==typeof(SqlDecimal)){
            Put(ref place,new SqlDecimal(NumberOf(mark)));
        }else if(type==typeof(SqlDateTime)){
            Put(ref place,new SqlDateTime(TimeOf(mark)));
        }else{
            throw new InvalidOperationException($"No sample value is defined for {type}.");
        }
    }
    /// <summary>保存先ではなく、試すための行に置くので、値をそろえない。</summary>
    private static void Put<T>(ref byte place,T value)=>Unsafe.WriteUnaligned(ref place,value);
    /// <summary>絶対値が 10 の7乗から9乗くらいで、小数点より下が20桁の数。</summary>
    private static decimal NumberOf(byte mark){
        var word=(int)(mark*0x01010101u);
        return new(word,word,word,(mark&1)!=0,20);
    }
    /// <summary>2000年から、1日と345.6789013秒ずつ進めた日時。</summary>
    private static DateTime TimeOf(byte mark)=>new(new DateTime(2000,1,1).Ticks+mark*(TimeSpan.TicksPerDay+3_456_789_013),(DateTimeKind)(mark&1));
}
