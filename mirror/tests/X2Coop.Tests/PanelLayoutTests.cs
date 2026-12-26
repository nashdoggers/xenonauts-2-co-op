using Xunit;
using X2Coop.UI;

namespace X2Coop.Tests
{
    /// <summary>Do the messages stay off each other, and do the windows fit the smallest screen (1280x720)?</summary>
    public class PanelLayoutTests
    {
        private static readonly float[] Heights = { 720f, 768f, 900f, 1080f };

        [Fact]
        public void PauseHintAndNotice_StartBelowEachOther()
        {
            foreach (bool pause in new[] { false, true })
            {
                foreach (bool answer in new[] { false, true })
                {
                    foreach (float hint in new[] { 0f, 30f, 49f })
                    {
                        float time = PanelLayout.TimeHeight(pause, answer);
                        Assert.Equal(pause || answer, time > 0f);
                        float hintTop = PanelLayout.Top + PanelLayout.Room(time), noticeTop = hintTop + PanelLayout.Room(hint);
                        Assert.True(hintTop >= PanelLayout.Top + time && noticeTop >= hintTop + hint);
                        if (time > 0f) { Assert.True(hintTop > PanelLayout.Top + time); }
                        if (hint > 0f) { Assert.True(noticeTop > hintTop + hint); }
                    }
                }
            }
            Assert.Equal(126f, PanelLayout.Top + PanelLayout.Room(PanelLayout.TimeHeight(false, false))); // alone: right under the banner
        }

        [Fact]
        public void AMessage_IsCentred_AndNeverWiderThanTheScreen()
        {
            float x, w;
            PanelLayout.Across(520f, 1920f, 0f, 0f, out x, out w);
            Assert.Equal(700f, x);
            Assert.Equal(520f, w);
            PanelLayout.Across(1400f, 1280f, 0f, 0f, out x, out w); // such a text wraps
            Assert.True(x >= 0f && x + w <= 1280f && w > 1200f);
        }

        [Fact]
        public void AMessage_GoesBesideTheOpenWindow()
        {
            float x, w;
            PanelLayout.Across(620f, 1280f, 8f, 468f, out x, out w); // the window where it opens, the notice of a refused save
            Assert.True(x >= 468f && w == 620f && x + w <= 1280f, x + " " + w);
            PanelLayout.Across(1100f, 1280f, 8f, 468f, out x, out w);
            Assert.True(x >= 468f && x + w <= 1280f && w > 700f, x + " " + w);
            PanelLayout.Across(620f, 1920f, 8f, 468f, out x, out w); // not in the way there
            Assert.Equal(650f, x);
            PanelLayout.Across(620f, 1280f, 800f, 1260f, out x, out w); // dragged to the right
            Assert.True(x >= 0f && x + w <= 800f && w == 620f, x + " " + w);
            PanelLayout.Across(500f, 800f, 170f, 630f, out x, out w); // no room on either side: the middle
            Assert.Equal(150f, x);
        }

        [Fact]
        public void AFullPackWindow_EndsOnTheScreen()
        {
            foreach (float h in Heights)
            {
                // It opens a fifth down. 49: its edge and the title row. 56: the two lines of text below the list.
                float end = h * 0.2f + 49f + PanelLayout.PackList(40, h) + 56f;
                Assert.True(end <= h, h + ": ends at " + end);
            }
            Assert.Equal(620f, PanelLayout.PackList(40, 1080f));
            Assert.Equal(10f * 27f + 12f, PanelLayout.PackList(10, 720f)); // a short list is as tall as it is
        }

        [Fact]
        public void TheSections_LeaveTheRestOfTheWindowOnTheScreen()
        {
            foreach (float h in Heights)
            {
                foreach (float rest in new[] { 180f, 300f, 400f })
                {
                    float list = PanelLayout.Sections(2000f, h, 130f, rest);
                    Assert.True(130f + rest + list <= h, h + " with " + rest + ": ends at " + (130f + rest + list));
                    Assert.True(list >= 160f);
                }
            }
            Assert.Equal(560f, PanelLayout.Sections(2000f, 1080f, 130f, 250f));
            Assert.Equal(108f, PanelLayout.Sections(100f, 720f, 130f, 250f));
            Assert.Equal(160f, PanelLayout.Sections(2000f, 720f, 600f, 250f)); // dragged down: still something to scroll
        }
    }
}
