namespace Seamless.Management;

internal static class TextPreview{
    internal static ReadOnlySpan<char> Prefix(ReadOnlySpan<char> text,int limit){
        if(text.Length<=limit){return text;}
        return text[..(SplitsPair(text,limit)?limit-1:limit)];
    }

    internal static string LogTail(string log,int limit){
        if(log.Length<=limit){return log;}
        var start=log.Length-limit;
        if(SplitsPair(log,start)){start++;}
        return string.Concat("…",log.AsSpan(start));
    }

    private static bool SplitsPair(ReadOnlySpan<char> text,int offset)=>
        offset>0&&offset<text.Length&&char.IsHighSurrogate(text[offset-1])&&char.IsLowSurrogate(text[offset]);
}
