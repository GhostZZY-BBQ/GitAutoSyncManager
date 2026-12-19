namespace GasM.Core.Gitignore;

/// <summary>
/// 本地内置 .gitignore 规则库（参考 GitHub github/gitignore 的精选安全子集，完全离线）。
/// 仅收录"安全"规则：依赖/构建产物目录、操作系统杂项、IDE 元数据、明确的编译产物扩展名；
/// 不整体忽略 tests/、tools/、packages/、src/ 等受保护目录，也不使用源码扩展名的全局忽略规则。
/// 该约束由 <see cref="GitignoreSafety"/> 在合并时二次把关。
/// </summary>
public sealed class GitignoreRuleLibrary
{
    /// <summary>全部内置模板（顺序即建议追加顺序）。</summary>
    public IReadOnlyList<GitignoreTemplate> All { get; }

    private GitignoreRuleLibrary()
    {
        All = new List<GitignoreTemplate>
        {
            // ---- 操作系统杂项（纯垃圾文件，安全通用，始终建议）----
            Windows,
            MacOs,
            Linux,

            // ---- IDE 元数据 ----
            VisualStudio,
            JetBrains,
            VsCode,

            // ---- 语言/技术栈 ----
            DotNet,
            Cpp,
            Python,
            NodeJs,
            Java,
            Rust,
            Go,
        };
    }

    /// <summary>按标识取模板；未找到返回 null。</summary>
    public GitignoreTemplate? Get(string id) =>
        All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 为某仓库选出应纳入的模板：操作系统模板始终包含（安全通用）；
    /// 语言/IDE 模板由 <see cref="ProjectTypeDetector"/> 依据标志文件/目录命中。
    /// </summary>
    public IReadOnlyList<GitignoreTemplate> SelectFor(string repoPath)
    {
        var detected = ProjectTypeDetector.Detect(repoPath, this);
        var result = new List<GitignoreTemplate>();
        foreach (var t in All)
        {
            if (t.Category == GitignoreTemplateCategory.Os || detected.Contains(t.Id))
                result.Add(t);
        }
        return result;
    }

    // ============================ 操作系统 ============================

    public static readonly GitignoreTemplate Windows = new()
    {
        Id = "windows",
        DisplayName = "Windows",
        Category = GitignoreTemplateCategory.Os,
        Markers = Array.Empty<string>(),
        Content = """
            Thumbs.db
            ehthumbs.db
            Desktop.ini
            $RECYCLE.BIN/
            """,
    };

    public static readonly GitignoreTemplate MacOs = new()
    {
        Id = "macos",
        DisplayName = "macOS",
        Category = GitignoreTemplateCategory.Os,
        Markers = Array.Empty<string>(),
        Content = """
            .DS_Store
            .AppleDouble
            .LSOverride
            ._.DS_Store
            .Spotlight-V100
            .Trashes
            .DocumentRevisions-V100
            .fseventsd
            .TemporaryItems
            .apdisk
            """,
    };

    public static readonly GitignoreTemplate Linux = new()
    {
        Id = "linux",
        DisplayName = "Linux",
        Category = GitignoreTemplateCategory.Os,
        Markers = Array.Empty<string>(),
        Content = """
            .directory
            .nfs*
            .fuse_hidden*
            .Trash-*
            """,
    };

    // ============================ IDE ============================

    public static readonly GitignoreTemplate VisualStudio = new()
    {
        Id = "visualstudio",
        DisplayName = "Visual Studio",
        Category = GitignoreTemplateCategory.Ide,
        Markers = new[] { ".vs/", "*.sln" },
        Content = """
            .vs/
            *.user
            *.suo
            *.userosscache
            *.sln.docstates
            *.VisualState
            """,
    };

    public static readonly GitignoreTemplate JetBrains = new()
    {
        Id = "jetbrains",
        DisplayName = "JetBrains (Rider/IDEA/...)",
        Category = GitignoreTemplateCategory.Ide,
        Markers = new[] { ".idea/", "*.iml", "*.iws" },
        Content = """
            .idea/
            *.iml
            *.iws
            *.ipr
            """,
    };

    public static readonly GitignoreTemplate VsCode = new()
    {
        Id = "vscode",
        DisplayName = "Visual Studio Code",
        Category = GitignoreTemplateCategory.Ide,
        Markers = new[] { ".vscode/" },
        Content = """
            .vscode/*
            !.vscode/settings.json
            !.vscode/tasks.json
            !.vscode/launch.json
            !.vscode/extensions.json
            """,
    };

    // ============================ 语言/技术栈 ============================

    public static readonly GitignoreTemplate DotNet = new()
    {
        Id = "dotnet",
        DisplayName = "C# / .NET",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "*.sln", "*.csproj", "*.fsproj", "*.vbproj", "global.json", "nuget.config" },
        Content = """
            # .NET 构建产物与 NuGet
            [Bb]in/
            [Oo]bj/
            [Dd]ebug/
            [Rr]elease/
            [Aa]rtifacts/
            x64/
            x86/
            *.nupkg
            *.snupkg
            project.lock.json
            project.assets.json
            *.user
            """,
    };

    public static readonly GitignoreTemplate Cpp = new()
    {
        Id = "cpp",
        DisplayName = "C / C++",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "CMakeLists.txt", "*.vcxproj", "*.cpp", "*.cc", "*.cxx", "Makefile.am", "configure.ac" },
        Content = """
            # C/C++ 编译产物与构建缓存
            *.o
            *.obj
            *.gch
            *.pch
            *.lo
            *.la
            .libs/
            CMakeFiles/
            CMakeCache.txt
            cmake_install.cmake
            """,
    };

    public static readonly GitignoreTemplate Python = new()
    {
        Id = "python",
        DisplayName = "Python",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "requirements.txt", "setup.py", "pyproject.toml", "Pipfile", "environment.yml", "setup.cfg", "*.py" },
        Content = """
            # Python 缓存、虚拟环境与打包产物
            __pycache__/
            *.py[cod]
            *$py.class
            *.egg-info/
            .eggs/
            *.egg
            .pytest_cache/
            .mypy_cache/
            .ruff_cache/
            .coverage
            htmlcov/
            .venv/
            venv/
            dist/
            build/
            """,
    };

    public static readonly GitignoreTemplate NodeJs = new()
    {
        Id = "nodejs",
        DisplayName = "Node.js",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "package.json", "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb" },
        Content = """
            # Node.js 依赖、缓存与日志
            node_modules/
            npm-debug.log*
            yarn-error.log*
            pnpm-debug.log*
            *.tsbuildinfo
            .eslintcache
            coverage/
            .next/
            .nuxt/
            .parcel-cache/
            """,
    };

    public static readonly GitignoreTemplate Java = new()
    {
        Id = "java",
        DisplayName = "Java",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "pom.xml", "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts", "*.java" },
        Content = """
            # Java 编译产物与构建目录
            *.class
            target/
            build/
            .gradle/
            hs_err_pid*
            replay_pid*
            """,
    };

    public static readonly GitignoreTemplate Rust = new()
    {
        Id = "rust",
        DisplayName = "Rust",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "Cargo.toml", "Cargo.lock", "*.rs" },
        Content = """
            # Rust / Cargo 构建产物
            target/
            *.rlib
            *.rmeta
            """,
    };

    public static readonly GitignoreTemplate Go = new()
    {
        Id = "go",
        DisplayName = "Go",
        Category = GitignoreTemplateCategory.Language,
        Markers = new[] { "go.mod", "go.sum", "*.go" },
        Content = """
            # Go 测试二进制（go.mod/go.sum 应当被跟踪，不做忽略）
            *.test
            """,
    };

    // 重要：Default 必须声明在所有模板静态字段之后。
    // 静态字段/属性初始化器按声明顺序执行；若 Default 先于模板初始化，
    // 构造函数读取 Windows…Go 时将得到 null，导致 All 含 null 并在后续遍历中抛 NullReferenceException。
    /// <summary>默认共享实例。</summary>
    public static GitignoreRuleLibrary Default { get; } = new();
}