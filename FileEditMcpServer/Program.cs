using System;
using System.IO;
using System.Linq;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[McpServerToolType]
public class FileEditServer
{
    [McpServerTool(Name = "get_file_line_count")]
    [Description("获取文件总行数")]
    public int GetFileLineCount([Description("文件路径")] string path)
    {
        return File.ReadAllLines(path).Length;
    }

    [McpServerTool(Name = "find_line_number")]
    [Description("在文件中搜索包含指定文本的行号")]
    public string FindLineNumber(
    [Description("文件路径")] string path,
    [Description("要搜索的文本")] string searchText,
    [Description("从后往前找")] bool reverse = false)
    {
        var lines = File.ReadAllLines(path);
        var comparer = StringComparison.Ordinal;

        if (reverse)
        {
            for (int i = lines.Length - 1; i >= 0; i--)
                if (lines[i].Contains(searchText, comparer))
                    return $"行 {i + 1}: {lines[i]}";
        }
        else
        {
            for (int i = 0; i < lines.Length; i++)
                if (lines[i].Contains(searchText, comparer))
                    return $"行 {i + 1}: {lines[i]}";
        }

        return "未找到";
    }

    [McpServerTool(Name = "read_file_lines")]
    [Description("读取文件指定行范围的内容")]
    public string ReadFileLines(
        [Description("文件路径")] string path,
        [Description("起始行号（从1开始）")] int startLine,
        [Description("结束行号（含）")] int endLine)
    {
        if (!File.Exists(path))
            return $"错误：文件不存在 - {path}";

        var lines = File.ReadAllLines(path);

        if (startLine < 1) startLine = 1;
        if (endLine > lines.Length) endLine = lines.Length;
        if (startLine > endLine) return "错误：起始行号大于结束行号";

        var selected = lines.Skip(startLine - 1).Take(endLine - startLine + 1);
        return string.Join("\n", selected);
    }

    [McpServerTool(Name = "insert_at_line")]
    [Description("在指定行号前或后插入文本。mode: before=插入到该行之前, after=插入到该行之后")]
    public string InsertAtLine(
        [Description("文件路径")] string path,
        [Description("行号（从1开始）")] int line,
        [Description("要插入的文本")] string content,
        [Description("插入模式：before 或 after")] string mode = "before")
    {
        if (!File.Exists(path))
            return $"错误：文件不存在 - {path}";

        var lines = File.ReadAllLines(path).ToList();

        if (line < 1 || line > lines.Count + 1)
            return $"错误：行号 {line} 超出范围 (1-{lines.Count})";

        if (mode == "before")
            lines.Insert(line - 1, content);
        else
            lines.Insert(line, content);

        File.WriteAllLines(path, lines);
        return $"成功：在行 {line} {mode} 插入 {content.Split('\n').Length} 行";
    }

    [McpServerTool(Name = "replace_lines")]
    [Description("替换文件中指定行范围的内容")]
    public string ReplaceLines(
        [Description("文件路径")] string path,
        [Description("起始行号")] int startLine,
        [Description("结束行号")] int endLine,
        [Description("新内容")] string newContent)
    {
        if (!File.Exists(path))
            return $"错误：文件不存在 - {path}";

        var lines = File.ReadAllLines(path).ToList();

        if (startLine < 1 || endLine > lines.Count || startLine > endLine)
            return $"错误：行号范围无效 ({startLine}-{endLine}, 文件共 {lines.Count} 行)";

        var newLines = newContent.Split('\n');
        lines.RemoveRange(startLine - 1, endLine - startLine + 1);
        lines.InsertRange(startLine - 1, newLines);

        File.WriteAllLines(path, lines);
        return $"成功：替换行 {startLine}-{endLine}，新内容 {newLines.Length} 行";
    }

    #region CodeAnalysis.CSharp
    [McpServerTool(Name = "insert_into_interface")]
    [Description("在C#接口中插入新成员（方法/属性/事件）。使用Roslyn语法树解析，按接口名定位，自动插入到闭合 } 前。不需要行号，不依赖字符串匹配。")]
    public string InsertIntoInterface(
    [Description("C# 文件路径")] string path,
    [Description("接口名称（不含 I 前缀也可，代码会模糊匹配）")] string interfaceName,
    [Description("要插入的成员代码，多个成员用换行分隔。例如：Task<OperationResult<int>> GetCountAsync(byte deviceId, CancellationToken ct = default);")] string membersCode)
    {
        if (!File.Exists(path))
            return $"错误：文件不存在 - {path}";

        string source;
        try
        {
            source = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return $"错误：读取文件失败 - {ex.Message}";
        }

        SyntaxTree tree;
        try
        {
            tree = CSharpSyntaxTree.ParseText(source);
        }
        catch (Exception ex)
        {
            return $"错误：语法解析失败 - {ex.Message}";
        }

        var root = tree.GetRoot();

        // 找接口：精确匹配 → 忽略 I 前缀 → 包含匹配
        var interfaces = root.DescendantNodes()
            .OfType<InterfaceDeclarationSyntax>()
            .ToList();

        if (!interfaces.Any())
            return "错误：文件中未找到任何接口定义";

        InterfaceDeclarationSyntax? iface = interfaces
            .FirstOrDefault(i => i.Identifier.Text.Equals(interfaceName, StringComparison.OrdinalIgnoreCase))
            ?? interfaces.FirstOrDefault(i => i.Identifier.Text.Equals("I" + interfaceName, StringComparison.OrdinalIgnoreCase))
            ?? interfaces.FirstOrDefault(i => i.Identifier.Text.Contains(interfaceName, StringComparison.OrdinalIgnoreCase));

        if (iface == null)
        {
            var names = string.Join(", ", interfaces.Select(i => i.Identifier.Text));
            return $"错误：未找到接口 '{interfaceName}'。文件中存在的接口：{names}";
        }

        // 解析要插入的成员
        var newMembers = new List<MemberDeclarationSyntax>();
        var memberLines = membersCode.Split('\n');
        var currentMember = new List<string>();

        foreach (var line in memberLines)
        {
            currentMember.Add(line);
            var joined = string.Join("\n", currentMember);
            // 尝试解析为成员声明
            var parsed = SyntaxFactory.ParseMemberDeclaration(joined);
            if (parsed != null)
            {
                newMembers.Add(parsed);
                currentMember.Clear();
            }
        }

        // 如果还有剩余的（可能最后一个没有分号或括号）
        if (currentMember.Any())
        {
            var joined = string.Join("\n", currentMember);
            var parsed = SyntaxFactory.ParseMemberDeclaration(joined);
            if (parsed != null)
                newMembers.Add(parsed);
        }

        if (!newMembers.Any())
            return "错误：未能解析出任何有效的成员声明。请检查方法签名格式是否正确（需要完整的 C# 方法签名，以分号结尾）";

        // 插入新成员（在现有成员列表末尾、闭合 } 之前）
        var updatedIface = iface.AddMembers(newMembers.ToArray());

        // 如果原接口没有换行格式，补一下缩进
        // 在闭合 } 前加一个空行再放新成员
        var newRoot = root.ReplaceNode(iface, updatedIface);

        try
        {
            // 写回文件
            File.WriteAllText(path, newRoot.ToFullString());
        }
        catch (Exception ex)
        {
            return $"错误：写入文件失败 - {ex.Message}";
        }

        return $"成功：向接口 '{iface.Identifier.Text}' 插入 {newMembers.Count} 个成员";
    }
    #endregion

    #region CodeAnalysis.CSharp
    [McpServerTool(Name = "insert_into_class")]
    [Description("在C#类中插入新成员（方法/属性/字段/事件/构造函数）。使用Roslyn语法树解析，按类名定位，自动插入到闭合 } 前。不需要行号，不依赖字符串匹配。")]
    public string InsertIntoClass(
        [Description("C# 文件路径")] string path,
        [Description("类名称（不含泛型参数，代码会模糊匹配）")] string className,
        [Description("要插入的成员代码，多个成员用换行分隔。例如：public int GetCount() => _count;\nprivate readonly int _count;")] string membersCode)
    {
        if (!File.Exists(path))
            return $"错误：文件不存在 - {path}";

        string source;
        try
        {
            source = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return $"错误：读取文件失败 - {ex.Message}";
        }

        SyntaxTree tree;
        try
        {
            tree = CSharpSyntaxTree.ParseText(source);
        }
        catch (Exception ex)
        {
            return $"错误：语法解析失败 - {ex.Message}";
        }

        var root = tree.GetRoot();

        // 找类：精确匹配 → 包含匹配
        var classes = root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .ToList();

        if (!classes.Any())
            return "错误：文件中未找到任何类定义";

        ClassDeclarationSyntax? cls = classes
            .FirstOrDefault(c => c.Identifier.Text.Equals(className, StringComparison.OrdinalIgnoreCase))
            ?? classes.FirstOrDefault(c => c.Identifier.Text.Contains(className, StringComparison.OrdinalIgnoreCase));

        if (cls == null)
        {
            var names = string.Join(", ", classes.Select(c => c.Identifier.Text));
            return $"错误：未找到类 '{className}'。文件中存在的类：{names}";
        }

        // 解析要插入的成员
        var newMembers = new List<MemberDeclarationSyntax>();
        var memberLines = membersCode.Split('\n');
        var currentMember = new List<string>();

        foreach (var line in memberLines)
        {
            currentMember.Add(line);
            var joined = string.Join("\n", currentMember);
            var parsed = SyntaxFactory.ParseMemberDeclaration(joined);
            if (parsed != null)
            {
                newMembers.Add(parsed);
                currentMember.Clear();
            }
        }

        // 剩余未解析的（可能最后一个没分号/括号）
        if (currentMember.Any())
        {
            var joined = string.Join("\n", currentMember);
            var parsed = SyntaxFactory.ParseMemberDeclaration(joined);
            if (parsed != null)
                newMembers.Add(parsed);
        }

        if (!newMembers.Any())
            return "错误：未能解析出任何有效的成员声明。请检查代码格式（方法/属性/字段需符合 C# 语法）";

        // 插入新成员（在现有成员列表末尾、闭合 } 之前）
        var updatedClass = cls.AddMembers(newMembers.ToArray());
        var newRoot = root.ReplaceNode(cls, updatedClass);

        try
        {
            File.WriteAllText(path, newRoot.ToFullString());
        }
        catch (Exception ex)
        {
            return $"错误：写入文件失败 - {ex.Message}";
        }

        return $"成功：向类 '{cls.Identifier.Text}' 插入 {newMembers.Count} 个成员";
    }
    #endregion

    #region CodeAnalysis.CSharp
    [McpServerTool(Name = "insert_into_struct")]
    [Description("在C#结构体中插入新成员（方法/属性/字段/事件）。使用Roslyn语法树解析，按结构体名定位，自动插入到闭合 } 前。不需要行号，不依赖字符串匹配。")]
    public string InsertIntoStruct(
        [Description("C# 文件路径")] string path,
        [Description("结构体名称（不含泛型参数，代码会模糊匹配）")] string structName,
        [Description("要插入的成员代码，多个成员用换行分隔。例如：public int X { get; set; }\npublic readonly int _y;")] string membersCode)
    {
        if (!File.Exists(path))
            return $"错误：文件不存在 - {path}";

        string source;
        try
        {
            source = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return $"错误：读取文件失败 - {ex.Message}";
        }

        SyntaxTree tree;
        try
        {
            tree = CSharpSyntaxTree.ParseText(source);
        }
        catch (Exception ex)
        {
            return $"错误：语法解析失败 - {ex.Message}";
        }

        var root = tree.GetRoot();

        // 找结构体：精确匹配 → 包含匹配
        var structs = root.DescendantNodes()
            .OfType<StructDeclarationSyntax>()
            .ToList();

        if (!structs.Any())
            return "错误：文件中未找到任何结构体定义";

        StructDeclarationSyntax? strct = structs
            .FirstOrDefault(s => s.Identifier.Text.Equals(structName, StringComparison.OrdinalIgnoreCase))
            ?? structs.FirstOrDefault(s => s.Identifier.Text.Contains(structName, StringComparison.OrdinalIgnoreCase));

        if (strct == null)
        {
            var names = string.Join(", ", structs.Select(s => s.Identifier.Text));
            return $"错误：未找到结构体 '{structName}'。文件中存在的结构体：{names}";
        }

        // 解析要插入的成员
        var newMembers = new List<MemberDeclarationSyntax>();
        var memberLines = membersCode.Split('\n');
        var currentMember = new List<string>();

        foreach (var line in memberLines)
        {
            currentMember.Add(line);
            var joined = string.Join("\n", currentMember);
            var parsed = SyntaxFactory.ParseMemberDeclaration(joined);
            if (parsed != null)
            {
                newMembers.Add(parsed);
                currentMember.Clear();
            }
        }

        if (currentMember.Any())
        {
            var joined = string.Join("\n", currentMember);
            var parsed = SyntaxFactory.ParseMemberDeclaration(joined);
            if (parsed != null)
                newMembers.Add(parsed);
        }

        if (!newMembers.Any())
            return "错误：未能解析出任何有效的成员声明。请检查代码格式（方法/属性/字段需符合 C# 语法）";

        // 插入新成员
        var updatedStruct = strct.AddMembers(newMembers.ToArray());
        var newRoot = root.ReplaceNode(strct, updatedStruct);

        try
        {
            File.WriteAllText(path, newRoot.ToFullString());
        }
        catch (Exception ex)
        {
            return $"错误：写入文件失败 - {ex.Message}";
        }

        return $"成功：向结构体 '{strct.Identifier.Text}' 插入 {newMembers.Count} 个成员";
    }
    #endregion
}

class Program
{
    static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<FileEditServer>();

        await builder.Build().RunAsync();
    }
}
