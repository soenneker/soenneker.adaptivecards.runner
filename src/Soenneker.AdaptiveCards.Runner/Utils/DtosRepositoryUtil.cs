using Soenneker.Utils.File.Abstract;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.AdaptiveCards.Runner.Utils.Abstract;
using Soenneker.Git.Util.Abstract;
using Soenneker.JsonSchema.ToCSharp;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Dotnet.Abstract;

namespace Soenneker.AdaptiveCards.Runner.Utils;

public sealed class DtosRepositoryUtil(IGitUtil gitUtil, IDotnetUtil dotnetUtil, IDirectoryUtil directoryUtil, IFileUtil fileUtil,
    IConfiguration configuration, ILogger<DtosRepositoryUtil> logger) : IDtosRepositoryUtil
{
    public async ValueTask Update(JsonSchemaToCSharpResult result, CancellationToken cancellationToken = default, string? updateDetails = null)
    {
        string? configuredDirectory = configuration["Dtos:Directory"];
        bool temporary = string.IsNullOrWhiteSpace(configuredDirectory);
        string? repository = temporary ? null : Path.GetFullPath(configuredDirectory!);
        string? token = configuration["GH:Token"];
        if (temporary && string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("GH:Token is required to update the DTO repository.");

        try
        {
            if (temporary)
                repository = await gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.TargetRepository}.git", token,
                    cancellationToken: cancellationToken);

            string projectDirectory = Path.Combine(repository!, "src", Constants.Library);
            string project = Path.Combine(projectDirectory, Constants.Library + ".csproj");
            if (!await fileUtil.Exists(project, cancellationToken))
                throw new FileNotFoundException("The DTO checkout must contain the Soenneker.AdaptiveCards.Dtos project.", project);

            string generatedDirectory = Path.GetFullPath(Path.Combine(projectDirectory, "Generated"));
            var files = new Dictionary<string, string?>(result.Files.Count, StringComparer.OrdinalIgnoreCase);
            string prefix = generatedDirectory + Path.DirectorySeparatorChar;
            foreach ((string relative, string source) in result.Files)
            {
                string path = Path.GetFullPath(Path.Combine(generatedDirectory, relative));
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Generated path escaped the DTO Generated directory.");
                if (!await fileUtil.Exists(path, cancellationToken))
                {
                    files.Add(path, source);
                    continue;
                }

                (bool generated, bool matches) = await InspectFile(path, source, cancellationToken);
                if (!generated)
                    throw new IOException("Refusing to overwrite a handwritten file: " + path);
                files.Add(path, matches ? null : source);
            }
            if (files.Count == 0)
                throw new InvalidOperationException("The schema generator returned no DTO files.");

            bool changed = false;
            foreach ((string path, string? source) in files)
            {
                if (source is null)
                    continue;
                await directoryUtil.Create(Path.GetDirectoryName(path)!, cancellationToken: cancellationToken);
                await fileUtil.Write(path, source, cancellationToken: cancellationToken);
                changed = true;
            }
            foreach (string path in await directoryUtil.GetFilesByExtension(generatedDirectory, ".cs", recursive: true, cancellationToken: cancellationToken))
            {
                if (files.ContainsKey(path) || !(await InspectFile(path, null, cancellationToken)).Generated)
                    continue;
                await fileUtil.Delete(path, cancellationToken: cancellationToken);
                changed = true;
            }

            if (!changed)
            {
                logger.LogInformation("{Library} is already up to date", Constants.Library);
                return;
            }
            if (!await dotnetUtil.Build(project, configuration: "Release", restore: true, verbosity: "minimal", cancellationToken: cancellationToken))
                throw new InvalidOperationException("The generated DTO library failed to build; changes were not committed or pushed.");

            if (temporary)
            {
                if (!await gitUtil.HasWorkingTreeChanges(repository!, cancellationToken))
                    return;
                string name = configuration["Git:Name"] ?? throw new InvalidOperationException("GIT__NAME is not set.");
                string email = configuration["Git:Email"] ?? throw new InvalidOperationException("GIT__EMAIL is not set.");
                await gitUtil.CommitAndPush(repository!, string.IsNullOrWhiteSpace(updateDetails) ? "Update Adaptive Cards DTOs from the latest schema" : $"Update Adaptive Cards DTOs ({updateDetails})", token!, name, email, cancellationToken);
                logger.LogInformation("Updated and pushed {Library}", Constants.Library);
            }
            else
                logger.LogInformation("Updated {Count} generated DTO files in {Repository}", files.Count, repository);
        }
        finally
        {
            if (temporary && repository is not null && await directoryUtil.Exists(repository))
            {
                string fullPath = Path.GetFullPath(repository);
                if (!fullPath.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Refusing to clean up a path outside the runner's temporary checkout.");
                await directoryUtil.Delete(fullPath, CancellationToken.None);
            }
        }
    }

    private static async ValueTask<(bool Generated, bool Matches)> InspectFile(string path, string? expected, CancellationToken cancellationToken)
    {
        const string marker = "// <auto-generated";
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        char[] buffer = ArrayPool<char>.Shared.Rent(4096);
        try
        {
            int offset = 0;
            while (true)
            {
                int count = await reader.ReadBlockAsync(buffer.AsMemory(0, expected is null ? marker.Length : buffer.Length), cancellationToken);
                if (offset == 0 && !buffer.AsSpan(0, count).StartsWith(marker, StringComparison.Ordinal))
                    return (false, false);

                if (expected is null)
                    return (true, false);
                if (count == 0)
                    return (true, offset == expected.Length);
                if (!expected.AsSpan(offset).StartsWith(buffer.AsSpan(0, count), StringComparison.Ordinal))
                    return (true, false);

                offset += count;
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
