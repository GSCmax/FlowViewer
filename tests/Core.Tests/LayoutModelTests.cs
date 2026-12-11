using FlowViewer.Core.Decoding;
using FlowViewer.Core.Layout;

namespace FlowViewer.Core.Tests;

public sealed class LayoutModelTests
{
    [Fact]
    public void EmptyHasNoItemsOrExtent()
    {
        var layout = new LayoutModel(0, 320);
        Assert.Equal(0, layout.Extent);
        Assert.Equal(-1, layout.FindIndexAt(999));
        Assert.Equal(0, layout.Restore(layout.Capture(99)));
    }

    [Fact]
    public void UnknownItemsUseMeanAndScaleWithWidth()
    {
        var layout = new LayoutModel(4, 100, 10);
        Assert.Equal(590, layout.Extent);
        layout.SetSize(0, new ImageSize(100, 200));
        layout.SetSize(2, new ImageSize(100, 100));
        Assert.Equal(150, layout.HeightAt(1));
        Assert.Equal(370, layout.TopOf(2));
        Assert.Equal(630, layout.Extent);
        layout.SetWidth(300);
        Assert.Equal(1830, layout.Extent);
        Assert.Equal(450, layout.HeightAt(3));
    }

    [Fact]
    public void OffsetUsesStableItemAndPositionAfterHeightCorrectionAboveIt()
    {
        var layout = new LayoutModel(4, 100, 10);
        var anchor = layout.Capture(325);
        Assert.Equal(new ScrollAnchor(2, 25, 25.0 / 150), anchor);
        layout.SetSize(0, new ImageSize(100, 240));
        Assert.Equal(525, layout.Restore(anchor));
        Assert.Equal(2, layout.FindIndexAt(525));
        layout.SetWidth(200);
        Assert.Equal(1061.6666666666667, layout.Restore(anchor, scaleInsideItem: true), 6);
    }

    [Fact]
    public void BinarySearchAgreesWithLinearReferenceAcrossFiftyThousandItems()
    {
        const int count = 50_000;
        var layout = new LayoutModel(count, 256, 8);
        var ratios = new double[count];
        var random = new Random(947);
        for (int index = 0; index < count; index += 3)
        {
            int height = random.Next(25, 1025);
            ratios[index] = height / 256.0;
            layout.SetSize(index, new ImageSize(256, height));
        }

        double estimate = ratios.Where(ratio => ratio > 0).Average();
        double offset = 0;
        for (int index = 0; index < count; index++)
        {
            double height = 256 * (ratios[index] > 0 ? ratios[index] : estimate);
            Assert.Equal(index, layout.FindIndexAt(offset + height / 2));
            Assert.InRange(Math.Abs(layout.TopOf(index) - offset), 0, 0.0001);
            offset += height + 8;
        }
        Assert.Equal(0, layout.FindIndexAt(-1));
        Assert.Equal(count - 1, layout.FindIndexAt(layout.Extent + 100));
    }

    [Fact]
    public void EdgesAndGapsResolveToExpectedItems()
    {
        var layout = new LayoutModel(2, 100, 10);
        layout.SetSize(0, new ImageSize(100, 100));
        Assert.Equal(0, layout.FindIndexAt(109));
        Assert.Equal(1, layout.FindIndexAt(110));
        Assert.Equal(210, layout.Extent);
    }
}
