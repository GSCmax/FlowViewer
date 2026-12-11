using FlowViewer.Core.Decoding;

namespace FlowViewer.Core.Layout;

public readonly record struct ScrollAnchor(int Index, double Offset, double Fraction);

public sealed class LayoutModel
{
    private readonly double[] _ratios;
    private readonly double[] _ratioTree;
    private readonly int[] _countTree;
    private double _knownRatio;
    private int _knownCount;

    public LayoutModel(int count, double width, double gap = 12)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfNegative(gap);
        Gap = gap;
        SetWidth(width);
        _ratios = new double[count];
        _ratioTree = new double[count + 1];
        _countTree = new int[count + 1];
    }

    public int Count => _ratios.Length;
    public double Width { get; private set; }
    public double Gap { get; }
    public double Extent => Count == 0 ? 0 : TopOf(Count) - Gap;
    private double EstimatedRatio => _knownCount == 0 ? 1.4 : _knownRatio / _knownCount;

    public void SetWidth(double width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        Width = width;
    }

    public void SetSize(int index, ImageSize size)
    {
        if (!size.IsValid)
            return;
        double ratio = size.AspectRatio;
        double previous = _ratios[index];
        if (previous == ratio)
            return;
        int added = previous == 0 ? 1 : 0;
        _ratios[index] = ratio;
        double difference = ratio - previous;
        _knownRatio += difference;
        _knownCount += added;
        for (int position = index + 1; position <= Count; position += position & -position)
        {
            _ratioTree[position] += difference;
            _countTree[position] += added;
        }
    }

    public double HeightAt(int index) => Width * (_ratios[index] > 0 ? _ratios[index] : EstimatedRatio);

    public double TopOf(int index)
    {
        if (index < 0 || index > Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        double ratio = 0;
        int known = 0;
        for (int position = index; position > 0; position -= position & -position)
        {
            ratio += _ratioTree[position];
            known += _countTree[position];
        }
        return Distance(index, ratio, known);
    }

    public int FindIndexAt(double y)
    {
        if (Count == 0)
            return -1;
        if (y <= 0)
            return 0;

        int index = 0;
        double ratio = 0;
        int known = 0;
        int step = 1 << System.Numerics.BitOperations.Log2((uint)Count);
        for (; step > 0; step >>= 1)
        {
            int next = index + step;
            if (next > Count)
                continue;
            double nextRatio = ratio + _ratioTree[next];
            int nextKnown = known + _countTree[next];
            if (Distance(next, nextRatio, nextKnown) <= y)
            {
                index = next;
                ratio = nextRatio;
                known = nextKnown;
            }
        }
        return Math.Min(index, Count - 1);
    }

    public ScrollAnchor Capture(double offset)
    {
        int index = FindIndexAt(offset);
        if (index < 0)
            return new ScrollAnchor(-1, 0, 0);
        double within = Math.Max(0, offset - TopOf(index));
        double height = HeightAt(index);
        return new ScrollAnchor(index, within, within / (height + Gap));
    }

    public double Restore(ScrollAnchor anchor, bool scaleInsideItem = false)
    {
        if (anchor.Index < 0 || anchor.Index >= Count)
            return 0;
        double span = HeightAt(anchor.Index) + Gap;
        double within = scaleInsideItem ? anchor.Fraction * span : Math.Min(anchor.Offset, Math.BitDecrement(span));
        return TopOf(anchor.Index) + within;
    }

    private double Distance(int index, double knownRatio, int knownCount) =>
        Width * (knownRatio + (index - knownCount) * EstimatedRatio) + index * Gap;
}
