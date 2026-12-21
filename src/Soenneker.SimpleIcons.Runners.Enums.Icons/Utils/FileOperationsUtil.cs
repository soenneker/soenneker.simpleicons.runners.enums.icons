using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Soenneker.Git.Util.Abstract;
using Soenneker.Hashing.XxHash;
using Soenneker.SimpleIcons.Runners.Enums.Icons.Utils.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.PooledStringBuilders;

namespace Soenneker.SimpleIcons.Runners.Enums.Icons.Utils;

/// <inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private const string HashFileName = "hash.txt";
    private const string CSharpKeywordSuffix = "Icon";
    private const string LeadingDigitPrefix = "Icon";

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal",
        "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float",
        "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new",
        "null", "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly", "ref", "return",
        "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try",
        "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while"
    };

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IGitUtil gitUtil, IDotnetUtil dotnetUtil)
    {
        _logger = logger;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken)
    {
        string? upstreamDirectory = null;
        string? targetDirectory = null;

        try
        {
            upstreamDirectory = await _gitUtil.CloneToTempDirectory(Constants.UpstreamRepositoryUrl, cancellationToken: cancellationToken);
            targetDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.TargetRepository}", cancellationToken: cancellationToken);

            string upstreamCommit = (await _gitUtil.Run("rev-parse HEAD", upstreamDirectory, log: false, cancellationToken: cancellationToken))[0].Trim();

            string generatedEnum = await GenerateEnum(upstreamDirectory, cancellationToken);
            string newHash = XxHash3Util.Hash(generatedEnum);

            string enumPath = Path.Combine(targetDirectory, "src", Constants.Library, Constants.EnumFileName);
            string hashPath = Path.Combine(targetDirectory, HashFileName);
            string? existingHash = await _fileUtil.TryRead(hashPath, cancellationToken: cancellationToken);

            if (StringComparer.Ordinal.Equals(existingHash?.Trim(), newHash))
            {
                _logger.LogInformation("SimpleIcons enum hash is already current at upstream commit {UpstreamCommit}", upstreamCommit);
                return;
            }

            await _fileUtil.Write(enumPath, generatedEnum, cancellationToken: cancellationToken);
            await _fileUtil.Write(hashPath, newHash, cancellationToken: cancellationToken);

            string projectPath = Path.Combine(targetDirectory, "src", Constants.Library, $"{Constants.Library}.csproj");

            await RestoreAndBuild(projectPath, cancellationToken);

            await CommitAndPush(targetDirectory, upstreamCommit, cancellationToken);

            _logger.LogInformation("Updated {Library} from simple-icons/simple-icons commit {UpstreamCommit}", Constants.Library, upstreamCommit);
        }
        finally
        {
            if (upstreamDirectory is not null)
                await _directoryUtil.DeleteIfExists(upstreamDirectory, cancellationToken);

            if (targetDirectory is not null)
                await _directoryUtil.DeleteIfExists(targetDirectory, cancellationToken);
        }
    }

    private async ValueTask<string> GenerateEnum(string upstreamDirectory, CancellationToken cancellationToken)
    {
        string iconsDirectory = Path.Combine(upstreamDirectory, "icons");

        List<string> iconFiles = await _directoryUtil.GetFilesByExtension(iconsDirectory, ".svg", cancellationToken: cancellationToken);
        var memberNames = new HashSet<string>(iconFiles.Count, StringComparer.Ordinal);

        int memberCount = 0;
        for (int i = 0; i < iconFiles.Count; i++)
        {
            string file = iconFiles[i];
            string name = Path.GetFileNameWithoutExtension(file);
            if (!string.IsNullOrWhiteSpace(name))
                iconFiles[memberCount++] = name;
        }

        iconFiles.Sort(0, memberCount, StringComparer.Ordinal);
        using var builder = new PooledStringBuilder(checked(256 + memberCount * 110));
        builder.Append("namespace Soenneker.SimpleIcons.Enums.Icons;\n");
        builder.Append('\n');
        builder.Append("/// <summary>\n");
        builder.Append("/// Represents the simple icon enum values.\n");
        builder.Append("/// </summary>\n");
        builder.Append("public enum ");
        builder.Append(Constants.EnumTypeName);
        builder.Append('\n');
        builder.Append("{\n");

        for (var i = 0; i < memberCount; i++)
        {
            builder.Append("    /// <summary>\n    /// Represents the ");
            string memberName = ToEnumMemberName(iconFiles[i]);
            if (!memberNames.Add(memberName))
                throw new InvalidOperationException($"Duplicate enum member generated: {memberName}");

            for (var j = 0; j < memberName.Length; j++)
            {
                char character = memberName[j];

                if (j > 0 && char.IsUpper(character))
                {
                    char previous = memberName[j - 1];
                    char? next = j + 1 < memberName.Length ? memberName[j + 1] : null;

                    if (char.IsLower(previous) || char.IsDigit(previous) || next.HasValue && char.IsLower(next.Value))
                        builder.Append(' ');
                }

                builder.Append(char.ToLowerInvariant(character));
            }

            builder.Append(" value.\n    /// </summary>\n    ");
            builder.Append(memberName);

            if (i < memberCount - 1)
                builder.Append(',');

            builder.Append('\n');
        }

        builder.Append("}\n");

        return builder.ToString();
    }

    private static string ToEnumMemberName(string iconName)
    {
        int capacity = checked(iconName.Length + LeadingDigitPrefix.Length + CSharpKeywordSuffix.Length);
        Span<char> buffer = capacity <= 256 ? stackalloc char[capacity] : new char[capacity];
        int length = 0;
        bool capitalize = true;

        foreach (char character in iconName)
        {
            if (char.IsAsciiLetterLower(character))
            {
                buffer[length++] = capitalize ? char.ToUpperInvariant(character) : character;
                capitalize = false;
                continue;
            }

            if (!char.IsLetterOrDigit(character))
            {
                capitalize = true;
                continue;
            }

            if (char.IsDigit(character))
            {
                if (length == 0)
                {
                    LeadingDigitPrefix.AsSpan().CopyTo(buffer);
                    length = LeadingDigitPrefix.Length;
                }

                buffer[length++] = character;
                capitalize = true;
                continue;
            }

            buffer[length++] = capitalize ? char.ToUpperInvariant(character) : char.ToLowerInvariant(character);
            capitalize = false;
        }

        if (length == 0)
            return LeadingDigitPrefix;

        if (CSharpKeywords.Contains(iconName))
        {
            CSharpKeywordSuffix.AsSpan().CopyTo(buffer[length..]);
            length += CSharpKeywordSuffix.Length;
        }

        return new string(buffer[..length]);
    }

    private async ValueTask CommitAndPush(string targetDirectory, string upstreamCommit, CancellationToken cancellationToken)
    {
        if (!await _gitUtil.HasWorkingTreeChanges(targetDirectory, cancellationToken))
            return;

        string name = GetRequiredEnvironmentVariable("GIT__NAME");
        string email = GetRequiredEnvironmentVariable("GIT__EMAIL");
        string token = GetRequiredEnvironmentVariable("GH__TOKEN");

        await _gitUtil.CommitAndPush(targetDirectory, $"Update SimpleIcons enum from upstream {upstreamCommit[..12]}", token, name, email, cancellationToken);
    }

    private async ValueTask RestoreAndBuild(string projectPath, CancellationToken cancellationToken)
    {
        await _dotnetUtil.Restore(projectPath, verbosity: "minimal", cancellationToken: cancellationToken);

        bool successful = await _dotnetUtil.Build(projectPath, configuration: "Release", restore: false, verbosity: "minimal", cancellationToken: cancellationToken);

        if (!successful)
            throw new InvalidOperationException($"{Constants.Library} build failed");
    }

    private static string GetRequiredEnvironmentVariable(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);

        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{name} is not set");

        return value;
    }

}
