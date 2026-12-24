using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace Reader.Controls;

public class SidebarResizeHandle : Grid
{
    public SidebarResizeHandle()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }
}
