using ClickableTransparentOverlay;
using Hexa.NET.ImGui;

namespace SimpleExample;

internal class SampleOverlay : Overlay
{
    private bool _wantKeepDemoWindow = true;
    private bool _sized;

    protected override Task PostInitialized()
    {
            this.VSync = false;
        return Task.CompletedTask;
    }

    protected override void Render()
    {
        if (!_sized)
        {
            _sized = true;
            Position = new System.Drawing.Point(50, 50);
            Size = new System.Drawing.Size(1280, 720);
        }

        ImGui.ShowDemoWindow(ref _wantKeepDemoWindow);
        if (!_wantKeepDemoWindow)
        {
            Close();
        }
    }
}
