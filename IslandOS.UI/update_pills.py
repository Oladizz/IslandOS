import re

with open('MainWindow.xaml', 'r') as f:
    content = f.read()

# Fix Tasks Panel Add button
old_tasks_header = """                        <Border Background="#1AFFFFFF" CornerRadius="16" Padding="16,8" Margin="0,0,0,16">
                            <Grid>
                                <TextBlock Text="+ New task" Foreground="#555555" FontSize="15" VerticalAlignment="Center"/>
                                <TextBlock Text="Add" Foreground="#333333" FontSize="15" FontWeight="SemiBold" HorizontalAlignment="Right" VerticalAlignment="Center"/>
                            </Grid>
                        </Border>"""

new_tasks_header = """                        <Grid Margin="0,0,0,16">
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="*"/>
                                <ColumnDefinition Width="Auto"/>
                            </Grid.ColumnDefinitions>
                            <Border Grid.Column="0" Background="#1AFFFFFF" CornerRadius="16" Padding="16,10" Margin="0,0,8,0">
                                <TextBlock Text="+ New task" Foreground="#555555" FontSize="15" VerticalAlignment="Center"/>
                            </Border>
                            <Border Grid.Column="1" Background="#1AFFFFFF" CornerRadius="16" Padding="16,10">
                                <TextBlock Text="Add" Foreground="#333333" FontSize="15" FontWeight="SemiBold" VerticalAlignment="Center"/>
                            </Border>
                        </Grid>"""

# Fix Clipboard Panel Clear button
old_clipboard_header = """                        <Grid Margin="0,0,0,16">
                            <Border Background="#1AFFFFFF" CornerRadius="16" Padding="16,10">
                                <StackPanel Orientation="Horizontal" Spacing="8">
                                    <FontIcon Glyph="&#xE721;" FontSize="14" Foreground="#8C8C8C"/>
                                    <TextBlock Text="Search, or type an app name" Foreground="#555555" FontSize="14"/>
                                </StackPanel>
                            </Border>
                            <TextBlock Text="Clear" Foreground="White" FontSize="14" FontWeight="SemiBold" HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,16,0"/>
                        </Grid>"""

new_clipboard_header = """                        <Grid Margin="0,0,0,16">
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="*"/>
                                <ColumnDefinition Width="Auto"/>
                            </Grid.ColumnDefinitions>
                            <Border Grid.Column="0" Background="#1AFFFFFF" CornerRadius="16" Padding="16,10" Margin="0,0,8,0">
                                <StackPanel Orientation="Horizontal" Spacing="8">
                                    <FontIcon Glyph="&#xE721;" FontSize="14" Foreground="#8C8C8C"/>
                                    <TextBlock Text="Search, or type an app name" Foreground="#555555" FontSize="14"/>
                                </StackPanel>
                            </Border>
                            <Border Grid.Column="1" Background="#1AFFFFFF" CornerRadius="16" Padding="16,10">
                                <TextBlock Text="Clear" Foreground="White" FontSize="14" FontWeight="SemiBold" VerticalAlignment="Center"/>
                            </Border>
                        </Grid>"""

content = content.replace(old_tasks_header, new_tasks_header)
content = content.replace(old_clipboard_header, new_clipboard_header)

with open('MainWindow.xaml', 'w') as f:
    f.write(content)
