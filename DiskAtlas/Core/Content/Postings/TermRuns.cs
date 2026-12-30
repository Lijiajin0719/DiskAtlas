namespace DiskAtlas.Core.Content.Postings;

// Token arrival is already ordered within a term: document, field, then position.
internal sealed class TermRuns
{
    private const int Shift = 14, PageSize = 1 << Shift, Mask = PageSize-1;
    // The writer leaves the four highest local document IDs unused.
    private const uint Escape = 0xfff00000;
    private readonly List<uint[]> _pages = [];
    private const int RunShift=12, RunCount=1<<RunShift;
    private readonly List<Run[]> _runs = [];
    private int _termCount;
    private int _next = 1;

    private struct Run
    {
        internal ulong InlineOrHead;
        internal int Tail;
        internal ushort Used;
        internal byte Level;
    }

    internal long AllocatedBytes => (long)_pages.Count*PageSize*4 + (long)_runs.Count*RunCount*16;
    private ref Run At(int i)=>ref _runs[i>>RunShift][i&(RunCount-1)];
    internal void NewTerm()
    {
        if((_termCount>>RunShift)==_runs.Count)_runs.Add(new Run[RunCount]);
        At(_termCount++)=default;
    }
    internal void Clear()
    {
        _termCount=0;
        _next = 1;
    }

    private static int Capacity(int level) => level switch {0 => 7, 1 => 31, 2 => 127, _ => 511};

    // Keep each block within a slab and put the successor in its first slot.
    private int Allocate(int capacity)
    {
        if ((_next & Mask) + capacity+1 > PageSize) _next = (_next+Mask)&~Mask;
        int next = _next;
        int slot = next >> Shift;
        if(slot == _pages.Count) _pages.Add(new uint[PageSize]);
        _pages[slot][next&Mask] = 0;
        _next += capacity+1;
        return next;
    }

    private void Push(ref Run r, uint v)
    {
        if(r.Used == Capacity(r.Level))
        {
            if (r.Level < 3) r.Level++;
            int block = Allocate(Capacity(r.Level));
            _pages[r.Tail>>Shift][r.Tail&Mask] = (uint)block;
            r.Tail = block;
            r.Used = 0;
        }
        _pages[r.Tail>>Shift][(r.Tail&Mask)+1+r.Used++] = v;
    }

    private void Pack(ref Run r, ulong key)
    {
        uint pos = (uint)key & ((1u<<25)-1);
        if(pos < 1u<<17)
            Push(ref r, (uint)(key>>25)<<17 | pos);
        else
        {
            Push(ref r, Escape | (uint)(key>>32)); Push(ref r,(uint)key);
        }
    }

    internal void Add(int term, ulong key)
    {
        ref var r = ref At(term);
        if(r.Tail == 0)
        {
            if(r.Used == 0)
            {
                r.InlineOrHead = key;
                r.Used = 1;
                return;
            }
            ulong first=r.InlineOrHead;
            r.Tail = Allocate(Capacity(0));
            r.InlineOrHead = (uint)r.Tail;
            r.Used = 0;
            Pack(ref r,first);
        }
        Pack(ref r,key);
    }

    internal bool TryGetSingleton(int term,out ulong occurrence)
    {
        var r=At(term);
        occurrence=r.InlineOrHead;
        return r.Tail==0&&r.Used==1;
    }

    internal Cursor Open(int term)
    {
        var r = At(term);
        return r.Tail==0 ? new Cursor(_pages,0,0,r.Used,r.InlineOrHead) :
            new Cursor(_pages,(int)r.InlineOrHead,r.Tail,r.Used,0);
    }

    internal struct Cursor
    {
        private readonly List<uint[]> _pages;
        private readonly int _tail, _used;
        private uint[]? _slab;
        private int _pos, _end, _level = 0, _next;
        private bool _single;
        internal ulong Current;
        internal Cursor(List<uint[]> pages,int head,int tail,int used,ulong inline)
        {
            _pages=pages;_tail=tail;_used=used;_slab=null;_pos=_end=0;_next=head;_single=head==0;Current=inline;
            if (!_single && !Advance()) throw new InvalidDataException("empty term run");
        }

        private bool NextSlab()
        {
            if(_next==0) return false;
            var slab=_pages[_next>>Shift];int start=_next&Mask;
            _slab=slab;_pos=start+1;_end=_pos+(_next==_tail?_used:Capacity(_level));
            if(_level<3) _level++;
            _next=(int)slab[start];
            return true;
        }

        private uint More()
        {
            if(_pos==_end && !NextSlab()) throw new InvalidDataException("unfinished position");
            return _slab![_pos++];
        }

        internal bool Advance()
        {
            if(_single) return false;
            if(_pos==_end && !NextSlab()) return false;
            uint packed=_slab![_pos++];
            Current=packed>=Escape ? More() | ((ulong)(packed&255)<<32) :
                ((ulong)(packed>>17)<<25) | (packed&((1u<<17)-1));
            return true;
        }
    }
}