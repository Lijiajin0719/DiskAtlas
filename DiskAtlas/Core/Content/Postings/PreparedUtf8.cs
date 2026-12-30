using System.Text;
using DiskAtlas.Core.Content;

namespace DiskAtlas.Core.Content.Postings;

internal static class PreparedUtf8
{
    internal static int CountSpacing(ReadOnlySpan<char> text)
    {
        int first=text.IndexOfAnyInRange('\u2E80','\uFFFF');
        if(first<0)return 0;
        int extra=0;
        foreach(char c in text[first..])
            if(c>='\u2E80' && ContentText.IsCjkChar(c))extra+=2;
        return extra;
    }

    // Every character spaced by IsCjkChar has exactly three bytes in valid UTF-8.
    internal static int NextCjk(ReadOnlySpan<byte> text)
    {
        int at=0;
        while(at+2<text.Length)
        {
            int skip=text[at..^2].IndexOfAnyInRange((byte)0xE2,(byte)0xEF);
            if(skip<0)return -1;
            at+=skip;
            char c=(char)(((text[at]&15)<<12)|((text[at+1]&63)<<6)|(text[at+2]&63));
            if(ContentText.IsCjkChar(c))return at;
            at+=3;
        }
        return -1;
    }

    internal static int SpaceUtf8(ReadOnlySpan<byte> text,int next,Span<byte> output)
    {
        int n=0;
        while(next>=0)
        {
            text[..next].CopyTo(output[n..]);n+=next;
            output[n++]=0x20;
            text.Slice(next,3).CopyTo(output[n..]);n+=3;
            output[n++]=0x20;
            text=text[(next+3)..];
            next=NextCjk(text);
        }
        text.CopyTo(output[n..]);
        return n+text.Length;
    }

    internal static int EncodeSpaced(ReadOnlySpan<char> text,Span<byte> output)
    {
        int start=0,pos=0;
        for(int i=0;i<text.Length;i++)
        {
            int c=text[i];
            if(c<0x2E80 || !ContentText.IsCjkChar((char)c))continue;
            int run=i-start;
            if(run==1 && text[start]<0x80)output[pos++]=(byte)text[start];
            else if(run>0)pos+=Encoding.UTF8.GetBytes(text.Slice(start,run),output[pos..]);
            output[pos++]=0x20;
            output[pos++]=(byte)(0xE0|(c>>12));
            output[pos++]=(byte)(0x80|((c>>6)&63));
            output[pos++]=(byte)(0x80|(c&63));
            output[pos++]=0x20;
            start=i+1;
        }
        if(start<text.Length)pos+=Encoding.UTF8.GetBytes(text[start..],output[pos..]);
        return pos;
    }
}

