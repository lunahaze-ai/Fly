using System.Windows.Forms;

namespace FlickFile.Tests;

public class OverlayTests
{
    /// <summary>Shows the overlay on the normal desktop for a moment; it never takes the focus.</summary>
    [Fact, Trait("Category", "Overlay")]
    public void FadesInAndOut()
    {
        Exception? error = null;
        var seen = new List<double>();
        var t = new Thread(() =>
        {
            try
            {
                using var o = new OverlayWindow(new AppConfig());
                o.Show();
                for (int i = 0; i < 3; i++)
                {
                    o.SetStatus(new TransferStatus(true, BatchKind.Files, "x", 1, 2, 3, 0));
                    Application.DoEvents(); seen.Add(o.Opacity);
                    o.SetStatus(null);
                    Application.DoEvents(); seen.Add(o.Opacity);
                }
            }
            catch (Exception e) { error = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        Assert.Null(error);
        Assert.Equal([0.8, 0.1, 0.8, 0.1, 0.8, 0.1], seen.Select(x => Math.Round(x, 1)));
    }
}
