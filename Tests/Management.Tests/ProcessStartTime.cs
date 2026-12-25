namespace Management.Tests;

/// <summary>子プロセスが自分で記録した開始時刻と、親から見た開始時刻が同じかを確かめる。</summary>
internal static class ProcessStartTime{
    public static void AssertSame(DateTime expected,DateTime actual){
        Assert.Equal(DateTimeKind.Utc,actual.Kind);
        if(OperatingSystem.IsLinux()){
            // Linux の開始時刻は起動からの経過で持たれ、UTC への換算はプロセスごとに少しずれる。
            // PID は呼び出し側が照合する。
            Assert.InRange((expected-actual).Duration(),TimeSpan.Zero,TimeSpan.FromSeconds(1));
            return;
        }
        Assert.Equal(expected,actual);
    }
}
