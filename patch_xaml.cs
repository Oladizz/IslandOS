using System;
using System.IO;
using System.Text.RegularExpressions;

class Program {
    static void Main() {
        var xaml = File.ReadAllText("IslandOS.UI/MainWindow.xaml");
        
        // Add Pointer events to RootGrid or IslandContainer
        xaml = xaml.Replace("<Grid x:Name=\"IslandContainer\"", "<Grid x:Name=\"IslandContainer\" PointerEntered=\"Island_PointerEntered\" PointerExited=\"Island_PointerExited\"");
        
        // Name the ActiveIndicator and use TranslateTransform
        xaml = xaml.Replace("<Ellipse Width=\"4\" Height=\"4\" Fill=\"#F5A623\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Top\" Margin=\"140,-6,0,0\"/>", 
                            "<Ellipse x:Name=\"ActiveIndicator\" Width=\"4\" Height=\"4\" Fill=\"#F5A623\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Top\" Margin=\"0,-6,0,0\">\n" +
                            "                            <Ellipse.RenderTransform>\n" +
                            "                                <TranslateTransform x:Name=\"IndicatorTransform\" X=\"140\" />\n" +
                            "                            </Ellipse.RenderTransform>\n" +
                            "                        </Ellipse>");
                            
        // Change Tabs to have PointerEntered/Exited for icon bounce
        xaml = xaml.Replace("PointerPressed=\"Tab_PointerPressed\"", "PointerPressed=\"Tab_PointerPressed\" PointerEntered=\"Tab_PointerEntered\" PointerExited=\"Tab_PointerExited\"");
        
        // Give FontIcons a name so we can animate them? Actually we can just animate the sender (Border).
        // Shelf items Drop
        xaml = xaml.Replace("<Border Grid.Row=\"0\"", "<Border AllowDrop=\"True\" DragOver=\"Shelf_DragOver\" Drop=\"Shelf_Drop\" Grid.Row=\"0\"");
        xaml = xaml.Replace("<Border Grid.Row=\"1\"", "<Border AllowDrop=\"True\" DragOver=\"Shelf_DragOver\" Drop=\"Shelf_Drop\" Grid.Row=\"1\"");
        
        File.WriteAllText("IslandOS.UI/MainWindow.xaml", xaml);
    }
}
