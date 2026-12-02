using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orbita.Core;

/// <summary>
/// Resultado da publicação de um projeto no GitHub.
/// </summary>
public sealed record GithubPublishOutcome(
    StudioProject Project,
    string Action,
    string? Message);

/// <summary>
/// Resultado da verificação de atualização na abertura do Orbita.
/// </summary>
public sealed record GithubStartupResult(
    string RepositoryPath,
    string Status,
    string Message,
    string? BackupBranch = null,
    int Ahead = 0,
    int Behind = 0);

/// <summary>
/// Guarda o último resultado da verificação de abertura, exposto em /api/state.
/// </summary>
public sealed class GithubStatusStore
{
    private readonly object gate = new();
    private IReadOnlyList<GithubStartupResult> last = [];
    public IReadOnlyList<GithubStartupResult> Last { get { lock (gate) return last; } }
    public void Set(IReadOnlyList<GithubStartupResult> results) { lock (gate) last = results; }
}

/// <summary>
/// Publicação automática de projetos no GitHub (sempre privado) e
/// verificação segura de atualização na abertura do Orbita.
///
/// Regras que não mudam:
/// - Todo repo criado aqui é PRIVADO. Não existe caminho para público.
/// - Sem gh autenticado e sem token, a criação do projeto NÃO trava:
///   o projeto fica local, marcado como GithubPendingSync.
/// - .env e segredos nunca entram no commit inicial.
/// - Na abertura, nunca há pull/merge automático com working tree sujo:
///   cria-se uma branch de backup e avisa-se. Só fast-forward com
///   working tree limpo.
/// </summary>
public sealed partial class GithubPublisher
{
    public const string DefaultGitignore =
        ".env\n.env.*\n!.env.example\nnode_modules/\nbin/\nobj/\n*.sqlite*\n*.db\n.vs/\ndist/\nbuild/\n";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly string? git;
    private readonly string? gh;
    private readonly string logPath;

    public GithubPublisher(string logPath)
    {
        this.logPath = logPath;
        git = LocalTools.Locate("git");
        gh = LocalTools.Locate("gh");
    }

    public bool GitAvailable => git != null;
    public bool GhAvailable => gh != null;
    public static bool SyncEnabled => Environment.GetEnvironmentVariable("ORBITA_GITHUB_SYNC") != "0";
    public static bool AutoUpdateEnabled => Environment.GetEnvironmentVariable("ORBITA_AUTO_UPDATE") != "0";

    public void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath,
                $"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z github: {message}\n", new UTF8Encoding(false));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Slug de repo a partir do nome do projeto: minúsculas, hífen, sem acento.</summary>
    public static string Slugify(string name)
    {
        var normalized = (name ?? "").Normalize(NormalizationForm.FormD);
        var withoutAccents = new string(normalized
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        var slug = SlugChars().Replace(withoutAccents.ToLowerInvariant(), "-");
        slug = SlugCollapse().Replace(slug, "-").Trim('-');
        if (slug.Length > 100) slug = slug[..100].Trim('-');
        return slug.Length == 0 ? "projeto-orbita" : slug;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugChars();
    [GeneratedRegex("-{2,}")]
    private static partial Regex SlugCollapse();

    // ------------------------------------------------------------------
    // Publicação de projeto novo
    // ------------------------------------------------------------------

    /// <summary>
    /// Publica o workspace do projeto no GitHub como repo privado.
    /// Nunca lança exceção: qualquer falha marca GithubPendingSync e
    /// registra o motivo (sem token) em GithubLastError e no log.
    /// </summary>
    public async Task<GithubPublishOutcome> PublishAsync(StudioProject project, CancellationToken ct)
    {
        var slug = Slugify(project.Name);
        try
        {
            if (!SyncEnabled)
            {
                // Desligado por env: não é pendência, é escolha. Não marca nada.
                Log($"{slug}: auto-publish desligado (ORBITA_GITHUB_SYNC=0).");
                return new GithubPublishOutcome(project, "skipped",
                    "Auto-publish desligado (ORBITA_GITHUB_SYNC=0).");
            }
            if (git == null)
                return Pending(project, slug, "pending", "Git não encontrado; projeto criado só local.");

            var workspace = project.Workspace;
            Directory.CreateDirectory(workspace);

            // Remote já existe? Não tocar nele: registra e deixa o sync manual decidir.
            var existingRemote = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
                "remote", "get-url", "origin");
            if (existingRemote.Code == 0)
            {
                var repo = ParseGithubRepo(existingRemote.Output.Trim());
                var updated = project with
                {
                    GithubRepo = repo,
                    GithubUrl = repo == null ? null : $"https://github.com/{repo}",
                    GithubPrivate = true,
                    GithubPendingSync = true,
                    GithubLastError = "Remote origin já existia; publicação automática não alterou o remote."
                };
                Log($"{slug}: remote origin já existia ({repo ?? "?"}); nada alterado.");
                return new GithubPublishOutcome(updated, "existing-remote",
                    "Remote origin já existia; nada foi alterado. Use o sync manual para empurrar.");
            }

            EnsureGitignore(workspace);
            await InitAndCommitAsync(workspace, ct);

            var branch = await CurrentBranchAsync(workspace, ct);
            string? repoFullName = null;
            string? repoUrl = null;

            // Caminho 1: gh, quando disponível e autenticado.
            if (gh != null && await GhAuthenticatedAsync(ct))
            {
                var created = await CreateWithGhAsync(slug, workspace, ct);
                if (created.Ok)
                {
                    repoFullName = created.Repo;
                    repoUrl = created.Url;
                }
                else if (created.AlreadyExists)
                {
                    // O repo já existe no GitHub (ex.: criado antes e apagado local).
                    // Adota o remote existente em vez de falhar.
                    repoFullName = created.Repo;
                    repoUrl = created.Url;
                    await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
                        "remote", "add", "origin", $"https://github.com/{repoFullName}.git");
                }
                else
                {
                    Log($"{slug}: gh repo create falhou: {created.Error}");
                }
            }

            // Caminho 2: API do GitHub com token (ORBITA_GITHUB_TOKEN ou `gh auth token`).
            if (repoFullName == null)
            {
                var token = ResolveToken(ct);
                if (token != null)
                {
                    var created = await CreateWithApiAsync(slug, token, ct);
                    if (created.Ok)
                    {
                        repoFullName = created.Repo;
                        repoUrl = created.Url;
                        await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
                            "remote", "add", "origin", $"https://github.com/{repoFullName}.git");
                    }
                    else
                    {
                        Log($"{slug}: API do GitHub falhou: {created.Error}");
                    }
                }
            }

            if (repoFullName == null)
            {
                return Pending(project, slug, "pending",
                    "Sem gh autenticado e sem token (ORBITA_GITHUB_TOKEN); projeto criado só local.");
            }

            var push = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(60),
                "push", "-u", "origin", branch);
            if (push.Code != 0)
            {
                var updated = project with
                {
                    GithubRepo = repoFullName,
                    GithubUrl = repoUrl,
                    GithubPrivate = true,
                    GithubPendingSync = true,
                    GithubLastError = Short(Sanitize(push.Error))
                };
                Log($"{slug}: repo {repoFullName} criado, mas o push falhou: {Short(Sanitize(push.Error))}");
                return new GithubPublishOutcome(updated, "repo-created-push-failed",
                    "Repo privado criado, mas o push falhou. Tente o sync manual.");
            }

            var done = project with
            {
                GithubRepo = repoFullName,
                GithubUrl = repoUrl,
                GithubPrivate = true,
                GithubPendingSync = false,
                GithubLastSyncUtc = DateTimeOffset.UtcNow,
                GithubLastError = null
            };
            Log($"{slug}: publicado em {repoUrl} (privado).");
            return new GithubPublishOutcome(done, "published", $"Repo privado criado: {repoUrl}");
        }
        catch (OperationCanceledException)
        {
            return Pending(project, slug, "pending", "Publicação cancelada por tempo limite; tente o sync manual.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or HttpRequestException)
        {
            return Pending(project, slug, "pending", Short(Sanitize(error.Message)));
        }
    }

    private GithubPublishOutcome Pending(StudioProject project, string slug, string action, string reason)
    {
        var updated = project with
        {
            // Sem remote confirmado, não afirmar o repo: só o slug pretendido fica no log.
            GithubRepo = null,
            GithubUrl = null,
            GithubPrivate = true,
            GithubPendingSync = true,
            GithubLastError = Short(reason)
        };
        Log($"{slug}: {action} — {reason}");
        return new GithubPublishOutcome(updated, action, reason);
    }

    /// <summary>Retenta a publicação de um projeto marcado como pendente.</summary>
    public Task<GithubPublishOutcome> RetryAsync(StudioProject project, CancellationToken ct)
        => PublishAsync(project, ct);

    // ------------------------------------------------------------------
    // Verificação segura na abertura
    // ------------------------------------------------------------------

    /// <summary>
    /// Procura a raiz do repo Orbita-Studio subindo a partir de um caminho,
    /// ou usa ORBITA_REPO_PATH. Retorna null quando não há checkout local.
    /// </summary>
    public static string? FindRepositoryRoot(string startPath)
    {
        if (Environment.GetEnvironmentVariable("ORBITA_REPO_PATH") is { Length: > 0 } configured
            && Directory.Exists(Path.Combine(configured, ".git")))
            return Path.GetFullPath(configured);
        var dir = new DirectoryInfo(Path.GetFullPath(startPath));
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            if (!Directory.Exists(Path.Combine(dir.FullName, ".git"))) continue;
            var remote = RunSync(LocalTools.Locate("git") ?? "git", dir.FullName, "remote", "get-url", "origin");
            if (remote.Code == 0 && remote.Output.Contains("Orbita-Studio", StringComparison.OrdinalIgnoreCase))
                return dir.FullName;
            // Checkout sem remote do Orbita-Studio: aceita se o nome da pasta for o repo.
            if (string.Equals(dir.Name, "Orbita-Studio", StringComparison.OrdinalIgnoreCase))
                return dir.FullName;
        }
        return null;
    }

    /// <summary>
    /// Verificação de atualização de UM repo. Só faz fast-forward com
    /// working tree limpo. Com sujeira, divergência ou worktree de missão
    /// ativa, cria branch de backup e NÃO mexe em nada.
    /// </summary>
    public async Task<GithubStartupResult> CheckForUpdatesAsync(string repoPath, CancellationToken ct)
    {
        if (!AutoUpdateEnabled)
            return new GithubStartupResult(repoPath, "disabled", "Verificação desligada (ORBITA_AUTO_UPDATE=0).");
        if (git == null)
            return new GithubStartupResult(repoPath, "no-git", "Git não encontrado; abertura segue normal.");
        if (!Directory.Exists(Path.Combine(repoPath, ".git")))
            return new GithubStartupResult(repoPath, "no-repo", "Não é um repositório Git; abertura segue normal.");

        var top = await RunAsync(git!, repoPath, ct, TimeSpan.FromSeconds(15),
            "rev-parse", "--show-toplevel");
        if (top.Code != 0)
            return new GithubStartupResult(repoPath, "no-repo", "Git não conseguiu ler o repositório.");
        var root = Path.TrimEndingDirectorySeparator(top.Output.Trim());

        var inProgress = await CheckInProgressAsync(root, ct);
        var status = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "status", "--porcelain", "--untracked-files=normal");
        var stash = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15), "stash", "list");
        var worktrees = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "worktree", "list", "--porcelain");
        var linkedWorktrees = worktrees.Code == 0
            ? worktrees.Output.Split('\n').Count(l => l.StartsWith("worktree ", StringComparison.Ordinal)) - 1
            : 0;
        var dirty = inProgress != null
            || (status.Code == 0 && status.Output.Trim().Length > 0)
            || (stash.Code == 0 && stash.Output.Trim().Length > 0)
            || linkedWorktrees > 0;

        var head = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15), "rev-parse", "HEAD");
        var headSha = head.Code == 0 ? head.Output.Trim() : null;

        if (dirty)
        {
            var backup = await CreateBackupBranchAsync(root, ct);
            var reason = inProgress ?? (linkedWorktrees > 0
                ? $"worktree de missão ativa ({linkedWorktrees})"
                : "working tree sujo ou stash presente");
            var message = $"Alterações locais detectadas ({reason}). Nenhum merge/pull foi feito. " +
                $"Backup em '{backup}' a partir do HEAD atual.";
            Log($"{root}: {message}");
            return new GithubStartupResult(root, "dirty-backup", message, backup);
        }

        var fetch = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(60), "fetch", "origin", "--prune");
        if (fetch.Code != 0)
        {
            var message = "Sem acesso ao remote (rede ou remote ausente); abertura segue normal.";
            Log($"{root}: fetch falhou: {Short(Sanitize(fetch.Error))}");
            return new GithubStartupResult(root, "no-network", message);
        }

        var upstream = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        if (upstream.Code != 0)
            return new GithubStartupResult(root, "no-upstream",
                "Sem branch de acompanhamento no remote; abertura segue normal.");

        var counts = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "rev-list", "--left-right", "--count", "HEAD...@{u}");
        var parts = counts.Code == 0 ? counts.Output.Trim().Split('\t') : [];
        var ahead = parts.Length == 2 && int.TryParse(parts[0], out var a) ? a : 0;
        var behind = parts.Length == 2 && int.TryParse(parts[1], out var b) ? b : 0;

        if (ahead == 0 && behind == 0)
            return new GithubStartupResult(root, "up-to-date", "Já está atualizado com o remote.");
        if (ahead > 0 && behind == 0)
            return new GithubStartupResult(root, "ahead",
                $"Há {ahead} commit(s) local(is) à frente do remote; nada foi enviado.");
        if (ahead > 0 && behind > 0)
        {
            var backup = await CreateBackupBranchAsync(root, ct);
            var message = $"Histórico divergiu (local +{ahead}, remote +{behind}). Nenhum merge foi feito. " +
                $"Backup em '{backup}'. Resolva manualmente.";
            Log($"{root}: {message}");
            return new GithubStartupResult(root, "diverged", message, backup, ahead, behind);
        }

        var merge = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(60),
            "merge", "--ff-only", "@{u}");
        if (merge.Code != 0)
        {
            var backup = await CreateBackupBranchAsync(root, ct);
            var message = "Fast-forward não foi possível; nenhum merge foi feito. " +
                $"Backup em '{backup}'. Resolva manualmente.";
            Log($"{root}: {message}");
            return new GithubStartupResult(root, "ff-failed", message, backup, ahead, behind);
        }
        Log($"{root}: fast-forward aplicado ({behind} commit(s) do remote). HEAD anterior: {headSha?[..Math.Min(7, headSha.Length)]}");
        return new GithubStartupResult(root, "fast-forwarded",
            $"Atualizado com {behind} commit(s) do remote (fast-forward).", null, ahead, behind);
    }

    private async Task<string?> CheckInProgressAsync(string root, CancellationToken ct)
    {
        var gitDir = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "rev-parse", "--path-format=absolute", "--git-dir");
        if (gitDir.Code != 0) return null;
        var dir = gitDir.Output.Trim();
        if (File.Exists(Path.Combine(dir, "MERGE_HEAD"))) return "merge em andamento";
        if (File.Exists(Path.Combine(dir, "REBASE_HEAD")) || Directory.Exists(Path.Combine(dir, "rebase-merge"))
            || Directory.Exists(Path.Combine(dir, "rebase-apply"))) return "rebase em andamento";
        if (File.Exists(Path.Combine(dir, "CHERRY_PICK_HEAD"))) return "cherry-pick em andamento";
        if (File.Exists(Path.Combine(dir, "index.lock"))) return "lock de outra operação Git";
        return null;
    }

    private async Task<string> CreateBackupBranchAsync(string root, CancellationToken ct)
    {
        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        var name = $"orbita/local-{stamp}";
        for (var i = 2; i <= 9; i++)
        {
            var check = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
                "show-ref", "--verify", "--quiet", $"refs/heads/{name}");
            if (check.Code != 0) break;
            name = $"orbita/local-{stamp}-{i}";
        }
        var created = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15), "branch", name, "HEAD");
        return created.Code == 0 ? name : $"orbita/local-{stamp} (não criada: {Short(Sanitize(created.Error))})";
    }

    // ------------------------------------------------------------------
    // Auxiliares de processo / rede
    // ------------------------------------------------------------------

    private void EnsureGitignore(string workspace)
    {
        var path = Path.Combine(workspace, ".gitignore");
        try
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, DefaultGitignore, new UTF8Encoding(false));
                return;
            }
            var existing = File.ReadAllText(path);
            var missing = DefaultGitignore.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !existing.Contains(line, StringComparison.Ordinal)).ToArray();
            if (missing.Length > 0)
                File.AppendAllText(path, string.Join('\n', missing) + "\n", new UTF8Encoding(false));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task InitAndCommitAsync(string workspace, CancellationToken ct)
    {
        var isRepo = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "rev-parse", "--show-toplevel");
        if (isRepo.Code != 0)
            await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(30), "init", "--initial-branch=main");
        await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(30), "add", "--", ".gitignore");
        var staged = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "diff", "--cached", "--quiet", "--");
        if (staged.Code == 1)
            await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(30),
                "commit", "--no-gpg-sign", "-m", "Criar projeto no Orbita Studio");
    }

    private async Task<string> CurrentBranchAsync(string workspace, CancellationToken ct)
    {
        var branch = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "symbolic-ref", "--quiet", "--short", "HEAD");
        return branch.Code == 0 && branch.Output.Trim().Length > 0 ? branch.Output.Trim() : "main";
    }

    private async Task<bool> GhAuthenticatedAsync(CancellationToken ct)
    {
        if (gh == null) return false;
        var result = await RunAsync(gh, Directory.GetCurrentDirectory(), ct, TimeSpan.FromSeconds(15),
            "auth", "status");
        return result.Code == 0;
    }

    private async Task<(bool Ok, bool AlreadyExists, string? Repo, string? Url, string? Error)> CreateWithGhAsync(
        string slug, string workspace, CancellationToken ct)
    {
        var result = await RunAsync(gh!, workspace, ct, TimeSpan.FromSeconds(60),
            "repo", "create", slug, "--private", "--source", workspace, "--remote", "origin", "--push", "--confirm");
        if (result.Code == 0)
        {
            var view = await RunAsync(gh!, workspace, ct, TimeSpan.FromSeconds(15),
                "repo", "view", slug, "--json", "nameWithOwner,url", "--jq", ".nameWithOwner + \" \" + .url");
            var parts = view.Code == 0 ? view.Output.Trim().Split(' ', 2) : [];
            return parts.Length == 2
                ? (true, false, parts[0], parts[1], null)
                : (true, false, $"irwagner/{slug}", $"https://github.com/irwagner/{slug}", null);
        }
        var output = result.Output + result.Error;
        if (output.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            var view = await RunAsync(gh!, workspace, ct, TimeSpan.FromSeconds(15),
                "repo", "view", slug, "--json", "nameWithOwner,url", "--jq", ".nameWithOwner + \" \" + .url");
            var parts = view.Code == 0 ? view.Output.Trim().Split(' ', 2) : [];
            return parts.Length == 2
                ? (false, true, parts[0], parts[1], null)
                : (false, true, $"irwagner/{slug}", $"https://github.com/irwagner/{slug}", null);
        }
        return (false, false, null, null, Short(Sanitize(output)));
    }

    private string? ResolveToken(CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("ORBITA_GITHUB_TOKEN") is { Length: > 0 } envToken)
            return envToken.Trim();
        if (gh == null) return null;
        try
        {
            var result = RunSync(gh, Directory.GetCurrentDirectory(), "auth", "token");
            return result.Code == 0 && result.Output.Trim().Length > 0 ? result.Output.Trim() : null;
        }
        catch (Exception) { return null; }
    }

    private async Task<(bool Ok, string? Repo, string? Url, string? Error)> CreateWithApiAsync(
        string slug, string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/user/repos");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("Orbita-Studio");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Content = JsonContent.Create(new { name = slug, @private = true,
                description = "Projeto criado no Orbita Studio." });
            using var response = await Http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                var json = JsonNode.Parse(body);
                return (true, json?["full_name"]?.GetValue<string>(),
                    json?["html_url"]?.GetValue<string>(), null);
            }
            if ((int)response.StatusCode == 422)
            {
                // Repo já existe: tenta ler para adotar o remote.
                var owner = await GetGithubLoginAsync(token, ct);
                if (owner != null)
                {
                    using var get = new HttpRequestMessage(HttpMethod.Get,
                        $"https://api.github.com/repos/{owner}/{slug}");
                    get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    get.Headers.UserAgent.ParseAdd("Orbita-Studio");
                    get.Headers.Accept.ParseAdd("application/vnd.github+json");
                    using var got = await Http.SendAsync(get, ct);
                    if (got.IsSuccessStatusCode)
                    {
                        var json = JsonNode.Parse(await got.Content.ReadAsStringAsync(ct));
                        return (true, json?["full_name"]?.GetValue<string>(),
                            json?["html_url"]?.GetValue<string>(), null);
                    }
                }
            }
            return (false, null, null, Short($"GitHub API {(int)response.StatusCode}: {body}"));
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return (false, null, null, Short(Sanitize(error.Message)));
        }
    }

    private async Task<string?> GetGithubLoginAsync(string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("Orbita-Studio");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["login"]?.GetValue<string>();
        }
        catch (Exception) { return null; }
    }

    private static string? ParseGithubRepo(string remoteUrl)
    {
        // https://github.com/owner/repo(.git) ou git@github.com:owner/repo(.git)
        var clean = remoteUrl.Trim().TrimEnd('/');
        if (clean.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        var marker = "github.com/";
        var idx = clean.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return clean[(idx + marker.Length)..];
        idx = clean.IndexOf("github.com:", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? clean[(idx + "github.com:".Length)..] : null;
    }

    private static string Short(string text)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 200 ? clean[..200] : clean;
    }

    private static string Sanitize(string text)
    {
        // Nunca deixar um token vazar para log, erro de API ou projeto.json.
        if (Environment.GetEnvironmentVariable("ORBITA_GITHUB_TOKEN") is { Length: > 0 } token)
            text = text.Replace(token, "[token]", StringComparison.Ordinal);
        return text;
    }

    private async Task<(int Code, string Output, string Error)> RunAsync(
        string program, string workspace, CancellationToken ct, TimeSpan timeout, params string[] args)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        if (program == git)
        {
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.name=Orbita Studio");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.email=orbita@localhost");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("core.hooksPath=/dev/null");
        }
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Não foi possível iniciar {program}.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(linked.Token);
            var error = process.StandardError.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }

    private static (int Code, string Output, string Error) RunSync(
        string program, string workspace, params string[] args)
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Não foi possível iniciar {program}.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error);
    }
}
