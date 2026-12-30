using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace EHUploader;

/// <summary>
/// 勾选几本一起翻译：选 1 本日文生肉当翻译主目录，其余人工汉化版当基底（借用人工嵌字），
/// 按「混合翻译模板」生成提示词，预览微调后复制。
/// </summary>
public partial class HybridPromptWindow : FluentWindow
{
	private readonly string _root;
	private readonly IReadOnlyList<TabletItem> _items;
	private readonly Func<string> _getTemplate;
	private readonly Action<string> _saveTemplate;

	public string ResultText => PreviewBox.Text;

	public HybridPromptWindow(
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

		SummaryText.Text = $"已选 {items.Count} 本作品 · 默认把标题里没有汉化标记的那本当生肉，选错了在下面改。";
		RawBox.ItemsSource = items.Select(i => $"[{i.Gid}] {i.Title}").ToList();
		// 默认：第一本标题不带「中国翻訳 / 汉化 / Chinese」标记的当生肉，都带就取第一本
		int raw = items.ToList().FindIndex(i => !TabletPrompt.HasChineseTag(i.Title));
		RawBox.SelectedIndex = raw >= 0 ? raw : 0;
	}

	private TabletItem Raw => RawBox.SelectedIndex >= 0 && RawBox.SelectedIndex < _items.Count ? _items[RawBox.SelectedIndex] : null;

	private List<TabletItem> Refs => _items.Where(i => i != Raw).ToList();

	private void RawBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Rebuild();

	private void Rebuild()
	{
		TabletItem raw = Raw;
		List<TabletItem> refs = Refs;
		RefsText.Text = string.Join("\n", refs.Select(i => $"[{i.Gid}] {i.Title}"));

		// 开工前就能看出来的问题：生肉还没识别原文、人工版还没解压、标记看起来反了
		List<string> warns = new List<string>();
		if (raw != null)
		{
			string json = Path.Combine(TabletPrompt.WorkDir(_root, raw), "manga_translator_work", "json");
			if (!Directory.Exists(json) || !Directory.EnumerateFiles(json, "*_translations.json").Any())
			{
				warns.Add($"生肉 {raw.Gid} 还没有识别原文（manga_translator_work\\json 是空的），流程要求先跑完，可以先点「重新识别原文」。");
			}
			if (TabletPrompt.HasChineseTag(raw.Title))
			{
				warns.Add($"生肉 {raw.Gid} 的标题带汉化标记，确认它是日文原版。");
			}
		}
		foreach (TabletItem it in refs)
		{
			if (!Directory.Exists(TabletPrompt.WorkDir(_root, it)))
			{
				warns.Add($"人工汉化 {it.Gid} 还没有解压出原图文件夹。");
			}
			else if (!TabletPrompt.HasChineseTag(it.Title))
			{
				warns.Add($"人工汉化 {it.Gid} 的标题没有汉化标记，确认它是人工汉化版。");
			}
		}
		WarnText.Text = string.Join("\n", warns.Select(w => "⚠ " + w));
		WarnText.Visibility = warns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

		PreviewBox.Text = TabletPrompt.FillHybrid(_getTemplate(), _root, raw, refs);
	}

	private void EditTemplate_Click(object sender, RoutedEventArgs e)
	{
		PromptWindow dlg = new PromptWindow(
			_getTemplate(),
			"混合翻译提示词模板",
			TabletPrompt.DefaultHybridTemplate,
			TabletPrompt.HybridPlaceholders)
		{
			Owner = this,
		};
		if (dlg.ShowDialog() != true)
		{
			return;
		}
		_saveTemplate(dlg.Template);
		Rebuild();
	}

	private void Copy_Click(object sender, RoutedEventArgs e) => DialogResult = true;

	private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

	private void Window_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Escape)
		{
			DialogResult = false;
		}
		else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
		{
			e.Handled = true;
			DialogResult = true;
		}
	}
}
