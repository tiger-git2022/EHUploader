using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace EHUploader;

/// <summary>方案 A：复制导读提示词前的轻量预览微调弹窗，自动填入作者、作品与各卷路径清单。</summary>
public partial class GuidePromptWindow : FluentWindow
{
	private readonly string _root;
	private readonly IReadOnlyList<TabletItem> _items;
	private readonly Func<string> _getTemplate;
	private readonly Action<string> _saveTemplate;
	private bool _updating;

	public string ResultText => PreviewBox.Text;

	public GuidePromptWindow(
		string root,
		IReadOnlyList<TabletItem> items,
		Func<string> getTemplate,
		Action<string> saveTemplate)
	{
		_root = root ?? "";
		_items = items;
		_getTemplate = getTemplate;
		_saveTemplate = saveTemplate;
		InitializeComponent();
		BackdropGuard.AttachDialog(this);

		List<string> batches = items
			.Select(i => i.Folder ?? "")
			.Where(f => f.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
		SummaryText.Text = $"已选 {items.Count} 本作品"
			+ (batches.Count > 0 ? $" · 批次：{string.Join("、", batches)}" : "")
			+ " · 修改上方作者或系列名会自动刷新下方预览。";

		_updating = true;
		AuthorBox.Text = TabletPrompt.CombineAuthors(items);
		WorksBox.Text = TabletPrompt.CombineWorks(items);
		_updating = false;
		RebuildPreview();

		Loaded += delegate
		{
			WorksBox.Focus();
			WorksBox.SelectAll();
		};
	}

	private void RebuildPreview()
	{
		_updating = true;
		try
		{
			PreviewBox.Text = TabletPrompt.FillGuide(_getTemplate(), _root, _items, AuthorBox.Text, WorksBox.Text);
		}
		finally
		{
			_updating = false;
		}
	}

	private void Field_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (!_updating)
		{
			RebuildPreview();
		}
	}

	private void EditTemplate_Click(object sender, RoutedEventArgs e)
	{
		PromptWindow dlg = new PromptWindow(
			_getTemplate(),
			"导读提示词模板",
			TabletPrompt.DefaultGuideTemplate,
			TabletPrompt.GuidePlaceholders)
		{
			Owner = this,
		};
		if (dlg.ShowDialog() != true)
		{
			return;
		}
		_saveTemplate(dlg.Template);
		RebuildPreview();
	}

	private void Copy_Click(object sender, RoutedEventArgs e) => DialogResult = true;

	private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

	private void Window_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Escape)
		{
			DialogResult = false;
		}
		else if (e.Key == Key.Enter && (Keyboard.Modifiers == ModifierKeys.Control || sender == AuthorBox || sender == WorksBox || FocusManager.GetFocusedElement(this) != PreviewBox))
		{
			if (FocusManager.GetFocusedElement(this) != PreviewBox || Keyboard.Modifiers == ModifierKeys.Control)
			{
				e.Handled = true;
				DialogResult = true;
			}
		}
	}
}
