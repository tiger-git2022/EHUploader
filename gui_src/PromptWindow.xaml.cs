using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Wpf.Ui.Controls;

namespace EHUploader;

/// <summary>改「复制提示词」或「导读提示词」的模板：「恢复默认」把默认模板放回编辑框，点「保存」才生效。</summary>
public partial class PromptWindow : FluentWindow
{
	private readonly string _defaultTemplate;

	public string Template => TemplateBox.Text;

	public PromptWindow(
		string template,
		string title = "提示词模板",
		string defaultTemplate = TabletPrompt.DefaultTemplate,
		IEnumerable<(string Key, string Desc)> placeholders = null)
	{
		_defaultTemplate = defaultTemplate ?? TabletPrompt.DefaultTemplate;
		InitializeComponent();
		BackdropGuard.AttachDialog(this);
		Title = title;
		Bar.Title = title;
		TemplateBox.Text = template;
		IEnumerable<(string Key, string Desc)> list = placeholders ?? TabletPrompt.Placeholders;
		Legend.Text = "复制时会换成选中作品的内容：\n" + string.Join("\n", list.Select(p => p.Key + "　" + p.Desc));
	}

	private void Reset_Click(object sender, RoutedEventArgs e) => TemplateBox.Text = _defaultTemplate;

	private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

	private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
