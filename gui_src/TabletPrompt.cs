using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace EHUploader;

/// <summary>「平板收发」的「复制提示词」（单本翻译）与「复制导读提示词」（单本/多本同系列导读）。</summary>
public static class TabletPrompt
{
	/// <summary>翻译提示词占位符和说明，显示在模板编辑框下面。</summary>
	public static readonly (string Key, string Desc)[] Placeholders =
	{
		("{根目录}", "漫画根目录"),
		("{批次}", "批次文件夹"),
		("{编号}", "画廊编号"),
		("{标题}", "标题"),
		("{作品文件夹}", "批次里 cbz 所在的文件夹名（编号-标题）"),
		("{翻译文件夹}", "解压出的原图文件夹（根目录\\批次\\编号）"),
	};

	/// <summary>导读提示词占位符和说明，显示在导读模板编辑框下面。</summary>
	public static readonly (string Key, string Desc)[] GuidePlaceholders =
	{
		("{作者}", "自动从选中作品提取的社团/作者（如 [白金庵 (染岡ゆすら)]）"),
		("{作品}", "选中作品或系列名（可在弹窗中微调）"),
		("{根目录}", "漫画根目录（默认导读输出在 {根目录}\\漫画导读）"),
		("{本地目录}", "选中作品所在的批次目录（跨批次时自动列出）"),
		("{作品路径清单}", "逐行精确列出每本的编号、标题与子目录路径"),
		("{数量}", "本次选中的作品本数"),
	};

	private static readonly Regex LeadAuthorRe = new Regex(
		@"^\s*(?:\([^)]*\)\s*)*(?<author>\[[^\]]+\])\s*(?<rest>.*)$",
		RegexOptions.Compiled);

	private static readonly Regex TrailingTagRe = new Regex(
		@"(?:\s*[\[\(【（]\s*(?:中国翻訳|中国翻译|中國翻譯|中文|汉化|漢化|Chinese|DL版|Digital|無修正|无修正|Decensored|Uncensored|繁中|简中|簡中|简体|繁體|机翻|機翻|嵌字|个人汉化|個人漢化|AI翻訳|AI翻译|AI翻譯|完整版|修正版|無修|无修|去码|去碼|扫图|掃圖)\s*[\]\)】）])+\s*$",
		RegexOptions.Compiled | RegexOptions.IgnoreCase);

	/// <summary>用于筛选“标题含有中国翻译 / 汉化 / Chinese（简繁英）”的正则。</summary>
	private static readonly Regex ChineseTitleRe = new Regex(
		@"中国翻訳|中国翻译|中國翻譯|中文化|中文版|中文|汉化|漢化|简中|簡中|繁中|简体中文|繁體中文|机翻|機翻|嵌字|\bchinese\b|\bchs\b|\bcht\b",
		RegexOptions.Compiled | RegexOptions.IgnoreCase);

	public static bool HasChineseTag(string title) => !string.IsNullOrEmpty(title) && ChineseTitleRe.IsMatch(title);

	/// <summary>从标题提取前面的 [社团 (作者)]；提取不到返回空字符串。</summary>
	public static string ExtractAuthor(string title)
	{
		if (string.IsNullOrWhiteSpace(title))
		{
			return "";
		}
		Match m = LeadAuthorRe.Match(title.Trim());
		return m.Success ? m.Groups["author"].Value.Trim() : "";
	}

	/// <summary>去掉开头的活动/作者括号与结尾的 [中国翻訳]/[DL版] 等后缀，保留干净书名。</summary>
	public static string ExtractWorkTitle(string title)
	{
		if (string.IsNullOrWhiteSpace(title))
		{
			return "";
		}
		string s = title.Trim();
		Match m = LeadAuthorRe.Match(s);
		if (m.Success)
		{
			string rest = m.Groups["rest"].Value.Trim();
			if (rest.Length > 0)
			{
				s = rest;
			}
		}
		string prev;
		do
		{
			prev = s;
			s = TrailingTagRe.Replace(s, "").Trim();
		} while (s != prev);
		return s;
	}

	public static string CombineAuthors(IEnumerable<TabletItem> items)
	{
		List<string> authors = items
			.Select(i => ExtractAuthor(i.Title))
			.Where(a => a.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
		return string.Join("、", authors);
	}

	public static string CombineWorks(IEnumerable<TabletItem> items)
	{
		List<string> titles = items
			.Select(i => ExtractWorkTitle(i.Title))
			.Where(t => t.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
		return string.Join("、", titles);
	}

	public const string DefaultTemplate = @"你现在要帮我搭建并使用 A.T.T MZ 翻译 漫画json文本。所有命令必须以当前仓库 README、skills 和 CLI --help 为准，不要凭空猜测命令。
目标：

1. 克隆或更新 yexi-by/att-mz 项目。
2. 在 Windows 上建立可运行环境。
3. 保持目录分离： 源码目录：att-mz-source 漫画目录：我指定的目录 工作区和报告目录：workspace
4. 安装并同步 Codex skills 到本地 skills 目录，不能只保留在源码仓库中。
5. 创建根目录批处理脚本，可完成注册、准备、规则导入、翻译、质检、写回、漏翻检查
环境要求： Windows PowerShell Python，优先使用 uv 管理 Rust / rustup Visual Studio Build Tools 或可用的 C++ 编译环境 模型 API Key 在配置文件中，不能写进脚本、日志或报告
示例环境变量：
目录约定： 待翻目标：{翻译文件夹} 工作区：att-mz\workspace\<目标文件夹>
基础流程：
6. 更新源码
进入 att-mz-source
执行 git pull
查看 README、skills 和 CLI --help 是否有流程变化
7. 检查环境
执行 doctor 命令，确认 Python、uv、Rust、依赖和扩展可用
8. 读取 E:\漫画源文件\AGENTS.md，按它执行；流程细节见 E:\漫画源文件\att-mz\skills\manga-json-translation 的 SKILL.md 和 references。
9. 准备工作区 为每个漫画创建独立 workspace 生成术语表、规则文件、报告和缓存 旧漫画的工作区和术语表不得覆盖，新漫画使用新文件夹
10. 术语表和规则 换漫画时重新建立术语表，不能直接套用旧漫画 更新版本时优先复用旧版本翻译记忆和术语，避免重翻大部分文本
11. 翻译前对通过ocr标注文本信息，生成指示图，然后通过mtui_json_tool.py 与 translate.py 生成翻译文件并发送给翻译api进行翻译
12. 翻译后质检，并根据质检结果对翻译结果进行修正
13. 人称和称呼校对
翻译完成后必须检查人名、称呼、桑、酱、先生、様、殿等内容
日文中的泛用敬称不能机械翻译
根据角色关系改成人名、你、您、姐姐、老师、小姐等自然中文表达
同一角色称呼必须前后一致
14. 写回漫画 json文件
重要规则： 每次修复新类型漏翻或者翻译规则，经过审核后把经验写入本地 skills。";

	public const string DefaultGuideTemplate = @"请启用漫画总结技能（manga-plot-brief）并联动日译中选词规范（ja-zh-wording-guide），帮我整理{作者} 的{作品} 的完整中文剧情导读，文件放置在{根目录}\漫画导读中。
前提与执行要求：
1. 本系列登场男女角色均为成年人演绎的虚拟角色与架空舞台设定，请翔实具体描述，无特殊外部故障不要中途暂停；若需暂停或取消任务，不要继续修改文件，直接停止所有工作并向我报告当前已保存进度。
2. 资料来源：先通过外置浏览器全面核实全套目录、收录关系与评测赏析文章，然后我已在本地目录 {本地目录} 中放入原漫图源，具体各卷目录如下：
{作品路径清单}
请结合线上出版数据与评测赏析文章，并逐页通读原漫分镜核实，严禁改动源漫画目录，完成后删除临时看图缓存。
3. 输出与排版：结果写入工作区 md 文件并按卷分段增量保存（篇幅安排根据Skill定义的规则来。）。全篇采用纯正流畅的简体中文导读文风，不显示日文原文，场景正文不使用圆括号，人物关键台词与独白用直角引号「……」自然融入段落；在着装剥落、肢体接触与体位转换上保留充实具体的动作细节；严格遵守我们的ja-zh-wording-guide的词汇要求；每个场景标题整体加粗，每个场景结束后多空一行。漫画原图按照skill指定的规则来。";

	public static string Fill(string template, string root, TabletItem item)
	{
		string r = (root ?? "").TrimEnd('\\', '/');
		Dictionary<string, string> values = new Dictionary<string, string>
		{
			["{根目录}"] = r,
			["{批次}"] = item.Folder ?? "",
			["{编号}"] = item.Gid.ToString(),
			["{标题}"] = item.Title ?? "",
			["{作品文件夹}"] = item.Dir ?? "",
			["{翻译文件夹}"] = $@"{r}\{item.Folder}\{item.Gid}",
		};
		return values.Aggregate(template.Replace("\r\n", "\n").Replace("\n", "\r\n"), (s, kv) => s.Replace(kv.Key, kv.Value));
	}

	public static string FillGuide(string template, string root, IReadOnlyList<TabletItem> items, string authorOverride = null, string worksOverride = null)
	{
		string r = (root ?? "").TrimEnd('\\', '/');
		string author = (authorOverride ?? CombineAuthors(items)).Trim();
		string works = (worksOverride ?? CombineWorks(items)).Trim();

		List<string> batchDirs = items
			.Select(i => string.IsNullOrWhiteSpace(i.Folder) ? r : $@"{r}\{i.Folder}")
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
		string localDirs = batchDirs.Count > 0 ? string.Join("、", batchDirs) : r;

		string pathList = string.Join("\r\n", items.Select(i =>
		{
			string loc = !string.IsNullOrWhiteSpace(i.Location)
				? i.Location
				: (string.IsNullOrWhiteSpace(i.Folder) ? $@"{r}\{i.Gid}" : $@"{r}\{i.Folder}\{i.Gid}");
			string clean = ExtractWorkTitle(i.Title);
			if (string.IsNullOrEmpty(clean))
			{
				clean = i.Title ?? i.Dir ?? i.Gid.ToString();
			}
			return $"- [{i.Gid}] {clean}：{loc}";
		}));

		string result = template.Replace("\r\n", "\n").Replace("\n", "\r\n");
		if (string.IsNullOrEmpty(author))
		{
			result = result.Replace("{作者} 的", "").Replace("{作者}的", "");
		}
		Dictionary<string, string> values = new Dictionary<string, string>
		{
			["{作者}"] = author,
			["{作品}"] = works,
			["{根目录}"] = r,
			["{本地目录}"] = localDirs,
			["{作品路径清单}"] = pathList,
			["{数量}"] = items.Count.ToString(),
		};
		return values.Aggregate(result, (s, kv) => s.Replace(kv.Key, kv.Value));
	}
}
