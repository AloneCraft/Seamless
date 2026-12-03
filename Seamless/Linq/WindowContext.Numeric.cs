using System;
using SystemEnumerable = global::System.Linq.Enumerable;

namespace Seamless.Linq;

public sealed partial class WindowContext<T> {
    public int Sum(Func<T,int> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public double Average(Func<T,int> selector)=>SystemEnumerable.Average(this.rows,selector);
    public int? Sum(Func<T,int?> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public double? Average(Func<T,int?> selector)=>SystemEnumerable.Average(this.rows,selector);
    public long Sum(Func<T,long> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public double Average(Func<T,long> selector)=>SystemEnumerable.Average(this.rows,selector);
    public long? Sum(Func<T,long?> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public double? Average(Func<T,long?> selector)=>SystemEnumerable.Average(this.rows,selector);
    public float Sum(Func<T,float> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public float Average(Func<T,float> selector)=>SystemEnumerable.Average(this.rows,selector);
    public float? Sum(Func<T,float?> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public float? Average(Func<T,float?> selector)=>SystemEnumerable.Average(this.rows,selector);
    public double Sum(Func<T,double> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public double Average(Func<T,double> selector)=>SystemEnumerable.Average(this.rows,selector);
    public double? Sum(Func<T,double?> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public double? Average(Func<T,double?> selector)=>SystemEnumerable.Average(this.rows,selector);
    public decimal Sum(Func<T,decimal> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public decimal Average(Func<T,decimal> selector)=>SystemEnumerable.Average(this.rows,selector);
    public decimal? Sum(Func<T,decimal?> selector)=>SystemEnumerable.Sum(this.rows,selector);
    public decimal? Average(Func<T,decimal?> selector)=>SystemEnumerable.Average(this.rows,selector);
}
