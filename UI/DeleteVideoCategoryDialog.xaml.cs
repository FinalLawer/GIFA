using System.Windows;
using Gifa.Core;

namespace Gifa.UI;

public partial class DeleteVideoCategoryDialog : Window
{
    internal DeleteVideoCategoryDialog(Window owner, string categoryName)
    {
        InitializeComponent();
        Owner = owner;
        CategoryName.Text = categoryName;
        CategoryImpact.Text = $"分类中的视频会移到「{GuideQueue.UnfiledLabel}」，观看进度会保留。";
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void DeleteClicked(object sender, RoutedEventArgs args) => DialogResult = true;
}
