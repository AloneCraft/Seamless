using System;
using System.Collections.Generic;
using SystemEnumerable = global::System.Linq.Enumerable;

namespace Seamless.Linq;

// 集計の結果は System.Linq に合わせる。整数は桁あふれで例外、float は double で足してから縮め、null は数えない。
public sealed partial class WindowContext<T> {
    public int Sum(Func<T,int> selector)=>
        this.TryPrefix(selector,default(int),static(state,row,select)=>checked(state+select(row)),out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public double Average(Func<T,int> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default(long),static(state,row,select)=>checked(state+select(row)),out var sum)?(double)sum/this.Count():SystemEnumerable.Average(this.Rows(),selector);
    public int? Sum(Func<T,int?> selector)=>
        this.TryPrefix(selector,default(int),static(state,row,select)=>select(row) is {} value?checked(state+value):state,out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public double? Average(Func<T,int?> selector)=>
        this.TryPrefix(selector,default((long Sum,long Count)),static(state,row,select)=>select(row) is {} value?(checked(state.Sum+value),state.Count+1):state,out var average)?
            average.Count==0?default(double?):(double)average.Sum/average.Count:SystemEnumerable.Average(this.Rows(),selector);
    public long Sum(Func<T,long> selector)=>
        this.TryPrefix(selector,default(long),static(state,row,select)=>checked(state+select(row)),out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public double Average(Func<T,long> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default(long),static(state,row,select)=>checked(state+select(row)),out var sum)?(double)sum/this.Count():SystemEnumerable.Average(this.Rows(),selector);
    public long? Sum(Func<T,long?> selector)=>
        this.TryPrefix(selector,default(long),static(state,row,select)=>select(row) is {} value?checked(state+value):state,out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public double? Average(Func<T,long?> selector)=>
        this.TryPrefix(selector,default((long Sum,long Count)),static(state,row,select)=>select(row) is {} value?(checked(state.Sum+value),state.Count+1):state,out var average)?
            average.Count==0?default(double?):(double)average.Sum/average.Count:SystemEnumerable.Average(this.Rows(),selector);
    public float Sum(Func<T,float> selector)=>
        this.TryPrefix(selector,default(double),static(state,row,select)=>checked(state+select(row)),out var sum)?(float)sum:SystemEnumerable.Sum(this.Rows(),selector);
    public float Average(Func<T,float> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default(double),static(state,row,select)=>checked(state+select(row)),out var sum)?(float)(sum/this.Count()):SystemEnumerable.Average(this.Rows(),selector);
    public float? Sum(Func<T,float?> selector)=>
        this.TryPrefix(selector,default(double),static(state,row,select)=>select(row) is {} value?checked(state+value):state,out var sum)?(float)sum:SystemEnumerable.Sum(this.Rows(),selector);
    public float? Average(Func<T,float?> selector)=>
        this.TryPrefix(selector,default((double Sum,long Count)),static(state,row,select)=>select(row) is {} value?(checked(state.Sum+value),state.Count+1):state,out var average)?
            average.Count==0?default(float?):(float)(average.Sum/average.Count):SystemEnumerable.Average(this.Rows(),selector);
    public double Sum(Func<T,double> selector)=>
        this.TryPrefix(selector,default(double),static(state,row,select)=>checked(state+select(row)),out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public double Average(Func<T,double> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default(double),static(state,row,select)=>checked(state+select(row)),out var sum)?sum/this.Count():SystemEnumerable.Average(this.Rows(),selector);
    public double? Sum(Func<T,double?> selector)=>
        this.TryPrefix(selector,default(double),static(state,row,select)=>select(row) is {} value?checked(state+value):state,out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public double? Average(Func<T,double?> selector)=>
        this.TryPrefix(selector,default((double Sum,long Count)),static(state,row,select)=>select(row) is {} value?(checked(state.Sum+value),state.Count+1):state,out var average)?
            average.Count==0?default(double?):average.Sum/average.Count:SystemEnumerable.Average(this.Rows(),selector);
    public decimal Sum(Func<T,decimal> selector)=>
        this.TryPrefix(selector,default(decimal),static(state,row,select)=>checked(state+select(row)),out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public decimal Average(Func<T,decimal> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default(decimal),static(state,row,select)=>checked(state+select(row)),out var sum)?sum/this.Count():SystemEnumerable.Average(this.Rows(),selector);
    public decimal? Sum(Func<T,decimal?> selector)=>
        this.TryPrefix(selector,default(decimal),static(state,row,select)=>select(row) is {} value?checked(state+value):state,out var sum)?sum:SystemEnumerable.Sum(this.Rows(),selector);
    public decimal? Average(Func<T,decimal?> selector)=>
        this.TryPrefix(selector,default((decimal Sum,long Count)),static(state,row,select)=>select(row) is {} value?(checked(state.Sum+value),state.Count+1):state,out var average)?
            average.Count==0?default(decimal?):average.Sum/average.Count:SystemEnumerable.Average(this.Rows(),selector);
}
