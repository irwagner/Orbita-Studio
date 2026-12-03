using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
/// - Antes de qualquer push, o repo remoto é verificado como privado.
/// - Sem gh autenticado e sem token, a criação do projeto NÃO trava:
///   o projeto fica local, marcado como GithubPendingSync.
/// - .env e segredos nunca entram no commit inicial.
/// - Na abertura, nunca há pull/merge automático com working tree sujo:
///   cria-se uma branch de backup apontando para o HEAD atual e avisa-se
///   (alterações não commitadas ficam apenas no working tree).
///   Só fast-forward com working tree limpo e verificado fail-closed.
/// </summary>
public sealed partial class GithubPublisher
{
    public const string DefaultGitignore =
        ".env\n.env.*\n!.env.example\n.token\n.tokens\n*.token\n.secrets\n*.pem\n*.key\nnode_modules/\nbin/\nobj/\n*.sqlite*\n*.db\n.vs/\ndist/\nbuild/\n";

    private static readonly HttpClient DefaultHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly object LogGate = new();
    private static readonly object SecretsGate = new();
    private static readonly HashSet<string> KnownSecrets = new(StringComparer.Ordinal);

    private readonly string? git;
    private readonly string? gh;
    private readonly string logPath;
    private readonly HttpClient http;
    private readonly string apiBaseUrl;

    public GithubPublisher(string logPath)
        : this(logPath, LocalTools.Locate("git"), LocalTools.Locate("gh"), null, null)
    {
    }

    internal GithubPublisher(string logPath, string? gitPath, string? ghPath,
        HttpClient? httpClient = null, string? apiBaseUrl = null)
    {
        this.logPath = logPath;
        git = gitPath;
        gh = ghPath;
        http = httpClient ?? DefaultHttp;
        this.apiBaseUrl = (apiBaseUrl ?? "https://api.github.com").TrimEnd('/');
    }

    public bool GitAvailable => git != null;
    public bool GhAvailable => gh != null;
    public static bool SyncEnabled => Environment.GetEnvironmentVariable("ORBITA_GITHUB_SYNC") != "0";
    public static bool AutoUpdateEnabled => Environment.GetEnvironmentVariable("ORBITA_AUTO_UPDATE") != "0";

    public void Log(string message)
    {
        var safe = Sanitize(message);
        try
        {
            lock (LogGate)
            {
                var dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(logPath,
                    $"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z github: {safe}\n", new UTF8Encoding(false));
            }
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
    [GeneratedRegex(@"(https?://)([^/\s@'""]+)@", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteUrlCredentials();
    [GeneratedRegex(@"((?:ssh|git)://)([^/\s@'""]+:[^/\s@'""]+)@", RegexOptions.IgnoreCase)]
    private static partial Regex SshUrlPasswordCredentials();
    [GeneratedRegex(@"(x-access-token:)([^\s@'""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex XAccessTokenPattern();
    [GeneratedRegex(@"(Authorization:\s*(?:Basic|Bearer|Token)\s+)(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizationHeaderSecret();
    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9_]{10,}|github_pat_[A-Za-z0-9_]{10,})\b")]
    private static partial Regex GithubTokenPattern();
    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex GithubSegmentPattern();

    // ------------------------------------------------------------------
    // Publicação de projeto novo e sync manual
    // ------------------------------------------------------------------

    /// <summary>
    /// Publica o workspace do projeto no GitHub como repo privado.
    /// Nunca lança exceção: qualquer falha marca GithubPendingSync e
    /// registra o motivo (sem token) em GithubLastError e no log.
    /// </summary>
    public Task<GithubPublishOutcome> PublishAsync(StudioProject project, CancellationToken ct)
        => PublishCoreAsync(project, manual: false, ct);

    /// <summary>Retenta manualmente a publicação/push de um projeto no GitHub.</summary>
    public Task<GithubPublishOutcome> RetryAsync(StudioProject project, CancellationToken ct)
        => PublishCoreAsync(project, manual: true, ct);

    private async Task<GithubPublishOutcome> PublishCoreAsync(
        StudioProject project, bool manual, CancellationToken ct)
    {
        var slug = Slugify(project.Name);
        string? token = null;
        try
        {
            if (!manual && !SyncEnabled)
            {
                // Desligado por env: não é pendência, é escolha. Não marca nada.
                // Sync manual (RetryAsync) continua funcionando mesmo com ORBITA_GITHUB_SYNC=0.
                Log($"{slug}: auto-publish desligado (ORBITA_GITHUB_SYNC=0).");
                return new GithubPublishOutcome(project, "skipped",
                    "Auto-publish desligado (ORBITA_GITHUB_SYNC=0).");
            }
            if (git == null)
                return Pending(project, slug, "pending", "Git não encontrado; projeto criado só local.");

            var workspace = project.Workspace;
            Directory.CreateDirectory(workspace);

            // Garante que o workspace não é subpasta de outro repositório Git.
            var rootCheck = await CheckWorkspaceRepoRootAsync(workspace, ct);
            if (!rootCheck.Ok)
                return Pending(project, slug, rootCheck.Action, rootCheck.Error!);

            // Verifica se já existe remote origin no workspace (apenas se o workspace já for repo próprio).
            var existingRemote = rootCheck.IsExistingRepo
                ? await RunAsync(git, workspace, ct, TimeSpan.FromSeconds(15), "remote", "get-url", "origin")
                : (Code: -1, Output: "", Error: "");

            if (existingRemote.Code == 0)
            {
                var remoteUrl = existingRemote.Output.Trim();
                var parsedRepo = ParseGithubRepo(remoteUrl);

                if (!manual)
                {
                    // Auto-publish de projeto novo nunca altera remote existente nem faz push.
                    // Nunca gravar GithubPrivate=true sem confirmar no GitHub que o repo é privado.
                    if (parsedRepo == null)
                    {
                        var updated = project with
                        {
                            GithubRepo = null,
                            GithubUrl = null,
                            GithubPrivate = false,
                            GithubPendingSync = true,
                            GithubLastError = "Remote origin já existia e não é um repositório GitHub reconhecido; nada foi alterado."
                        };
                        Log($"{slug}: remote origin já existia (não-GitHub); nada alterado.");
                        return new GithubPublishOutcome(updated, "existing-remote",
                            "Remote origin já existia; nada foi alterado. Use o sync manual para empurrar.");
                    }

                    token = await ResolveTokenAsync(ct);
                    var privacy = await VerifyGithubRepoPrivateAsync(parsedRepo, token, ct);
                    if (privacy.Verified && !privacy.IsPrivate)
                    {
                        var repoName = privacy.FullName ?? parsedRepo;
                        var repoLink = privacy.HtmlUrl ?? $"https://github.com/{repoName}";
                        var reason = "Remote origin aponta para um repositório PÚBLICO; o Orbita nunca publica em repo público.";
                        var updated = project with
                        {
                            GithubRepo = repoName,
                            GithubUrl = repoLink,
                            GithubPrivate = false,
                            GithubPendingSync = true,
                            GithubLastError = reason
                        };
                        Log($"{slug}: {reason} ({repoName})");
                        return new GithubPublishOutcome(updated, "public-repo-blocked", reason);
                    }

                    var confirmedPrivate = privacy.Verified && privacy.IsPrivate;
                    var finalRepo = privacy.FullName ?? parsedRepo;
                    var finalUrl = privacy.HtmlUrl ?? $"https://github.com/{finalRepo}";
                    var updatedExisting = project with
                    {
                        GithubRepo = finalRepo,
                        GithubUrl = finalUrl,
                        GithubPrivate = confirmedPrivate,
                        GithubPendingSync = true,
                        GithubLastError = confirmedPrivate
                            ? "Remote origin já existia; publicação automática não alterou o remote."
                            : "Remote origin já existia (privacidade ainda não confirmada); nada foi alterado."
                    };
                    Log($"{slug}: remote origin já existia ({finalRepo}, privado confirmado={confirmedPrivate}); nada alterado.");
                    return new GithubPublishOutcome(updatedExisting, "existing-remote",
                        "Remote origin já existia; nada foi alterado. Use o sync manual para empurrar.");
                }

                // Sync manual com remote origin existente (ex.: retry após falha no push):
                // SEMPRE verifica se o repo no GitHub é privado antes de qualquer push.
                if (parsedRepo == null)
                {
                    var reason = "Remote origin não é um repositório GitHub reconhecido; push abortado sem confirmar privacidade.";
                    var updated = project with
                    {
                        GithubRepo = null,
                        GithubUrl = null,
                        GithubPrivate = false,
                        GithubPendingSync = true,
                        GithubLastError = reason
                    };
                    Log($"{slug}: {reason}");
                    return new GithubPublishOutcome(updated, "pending", reason);
                }

                token = await ResolveTokenAsync(ct);
                var manualPrivacy = await VerifyGithubRepoPrivateAsync(parsedRepo, token, ct);
                if (!manualPrivacy.Verified)
                {
                    var reason = Short(Sanitize(manualPrivacy.Error
                        ?? "Não foi possível confirmar se o repositório remoto é privado; push abortado.", token));
                    var updated = project with
                    {
                        GithubRepo = parsedRepo,
                        GithubUrl = $"https://github.com/{parsedRepo}",
                        GithubPrivate = false,
                        GithubPendingSync = true,
                        GithubLastError = reason
                    };
                    Log($"{slug}: privacidade não confirmada para {parsedRepo}: {reason}");
                    return new GithubPublishOutcome(updated, "pending", reason);
                }

                if (!manualPrivacy.IsPrivate)
                {
                    var repoName = manualPrivacy.FullName ?? parsedRepo;
                    var repoLink = manualPrivacy.HtmlUrl ?? $"https://github.com/{repoName}";
                    var reason = "Repositório remoto é PÚBLICO; push abortado (o Orbita só publica em repositórios privados).";
                    var updated = project with
                    {
                        GithubRepo = repoName,
                        GithubUrl = repoLink,
                        GithubPrivate = false,
                        GithubPendingSync = true,
                        GithubLastError = reason
                    };
                    Log($"{slug}: {reason} ({repoName})");
                    return new GithubPublishOutcome(updated, "public-repo-blocked", reason);
                }

                EnsureGitignore(workspace);
                await InitAndCommitAsync(workspace, ct);
                var manualBranch = await CurrentBranchAsync(workspace, ct);
                var verifiedRepo = manualPrivacy.FullName ?? parsedRepo;
                var verifiedUrl = manualPrivacy.HtmlUrl ?? $"https://github.com/{verifiedRepo}";
                return await PushAndFinalizeAsync(project, slug, workspace, manualBranch,
                    verifiedRepo, verifiedUrl, token, ct);
            }

            // Ainda sem remote origin: garante .gitignore, inicializa/commita de forma segura e cria repo privado.
            EnsureGitignore(workspace);
            await InitAndCommitAsync(workspace, ct);

            var branch = await CurrentBranchAsync(workspace, ct);
            string? repoFullName = null;
            string? repoUrl = null;
            var verifiedPrivate = false;

            // Caminho 1: gh, quando disponível e autenticado.
            if (gh != null && await GhAuthenticatedAsync(ct))
            {
                var created = await CreateWithGhAsync(slug, workspace, ct);
                if (created.PublicBlocked)
                {
                    var reason = created.Error
                        ?? "Repositório existente no GitHub é PÚBLICO; push abortado.";
                    var blocked = project with
                    {
                        GithubRepo = created.Repo,
                        GithubUrl = created.Url,
                        GithubPrivate = false,
                        GithubPendingSync = true,
                        GithubLastError = Short(Sanitize(reason))
                    };
                    Log($"{slug}: {reason}");
                    return new GithubPublishOutcome(blocked, "public-repo-blocked", blocked.GithubLastError);
                }
                if (created.Ok && !string.IsNullOrWhiteSpace(created.Repo))
                {
                    repoFullName = created.Repo;
                    repoUrl = string.IsNullOrWhiteSpace(created.Url)
                        ? $"https://github.com/{repoFullName}"
                        : created.Url;
                    verifiedPrivate = created.IsPrivate;
                }
                else if (!string.IsNullOrWhiteSpace(created.Error))
                {
                    Log($"{slug}: gh repo create falhou: {created.Error}");
                }
            }

            // Caminho 2: API do GitHub com token (ORBITA_GITHUB_TOKEN ou `gh auth token`).
            if (string.IsNullOrWhiteSpace(repoFullName))
            {
                token = await ResolveTokenAsync(ct);
                if (token != null)
                {
                    var created = await CreateWithApiAsync(slug, token, ct);
                    if (created.PublicBlocked)
                    {
                        var reason = created.Error
                            ?? "Repositório existente no GitHub é PÚBLICO; push abortado.";
                        var blocked = project with
                        {
                            GithubRepo = created.Repo,
                            GithubUrl = created.Url,
                            GithubPrivate = false,
                            GithubPendingSync = true,
                            GithubLastError = Short(Sanitize(reason, token))
                        };
                        Log($"{slug}: {reason}");
                        return new GithubPublishOutcome(blocked, "public-repo-blocked", blocked.GithubLastError);
                    }
                    if (created.Ok && !string.IsNullOrWhiteSpace(created.Repo))
                    {
                        repoFullName = created.Repo;
                        repoUrl = string.IsNullOrWhiteSpace(created.Url)
                            ? $"https://github.com/{repoFullName}"
                            : created.Url;
                        verifiedPrivate = created.IsPrivate;
                    }
                    else if (!string.IsNullOrWhiteSpace(created.Error))
                    {
                        Log($"{slug}: API do GitHub falhou: {created.Error}");
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(repoFullName))
            {
                return Pending(project, slug, "pending",
                    "Sem gh autenticado e sem token (ORBITA_GITHUB_TOKEN); projeto criado só local.");
            }

            // Trava final de privacidade: NUNCA adicionar remote/push sem privacidade confirmada.
            if (!verifiedPrivate)
            {
                token ??= await ResolveTokenAsync(ct);
                var check = await VerifyGithubRepoPrivateAsync(repoFullName, token, ct);
                if (!check.Verified || !check.IsPrivate)
                {
                    var isPublic = check.Verified && !check.IsPrivate;
                    var reason = isPublic
                        ? "Repositório no GitHub é PÚBLICO; push abortado."
                        : Short(Sanitize(check.Error
                            ?? "Não foi possível confirmar se o repositório é privado; push abortado.", token));
                    var aborted = project with
                    {
                        GithubRepo = check.FullName ?? repoFullName,
                        GithubUrl = check.HtmlUrl ?? repoUrl,
                        GithubPrivate = false,
                        GithubPendingSync = true,
                        GithubLastError = reason
                    };
                    Log($"{slug}: {reason}");
                    return new GithubPublishOutcome(aborted, isPublic ? "public-repo-blocked" : "pending", reason);
                }
                repoFullName = check.FullName ?? repoFullName;
                repoUrl = check.HtmlUrl ?? repoUrl;
            }

            await EnsureOriginRemoteAsync(workspace, repoFullName, ct);

            // Resolve token para o push HTTPS (usado no fallback de API e quando gh não configurou git).
            token ??= await ResolveTokenAsync(ct);
            return await PushAndFinalizeAsync(project, slug, workspace, branch,
                repoFullName, repoUrl ?? $"https://github.com/{repoFullName}", token, ct);
        }
        catch (OperationCanceledException)
        {
            return Pending(project, slug, "pending", "Publicação cancelada por tempo limite; tente o sync manual.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or HttpRequestException
            or Win32Exception or UnauthorizedAccessException or JsonException)
        {
            return Pending(project, slug, "pending", Short(Sanitize(error.Message, token)));
        }
    }

    private async Task<GithubPublishOutcome> PushAndFinalizeAsync(
        StudioProject project, string slug, string workspace, string branch,
        string repoFullName, string repoUrl, string? token, CancellationToken ct)
    {
        var push = await PushWithAuthAsync(workspace, branch, token, ct);
        if (push.Code != 0)
        {
            var rawErr = string.IsNullOrWhiteSpace(push.Error) ? push.Output : push.Error;
            var safeErr = Short(Sanitize(rawErr, token));
            if (safeErr.Length == 0) safeErr = "Falha ao executar git push.";
            var updated = project with
            {
                GithubRepo = repoFullName,
                GithubUrl = repoUrl,
                GithubPrivate = true,
                GithubPendingSync = true,
                GithubLastError = safeErr
            };
            Log($"{slug}: repo {repoFullName} privado confirmado, mas o push falhou: {safeErr}");
            return new GithubPublishOutcome(updated, "repo-created-push-failed",
                "Repo privado pronto, mas o push falhou. Tente o sync manual.");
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
        return new GithubPublishOutcome(done, "published", $"Repo privado publicado: {repoUrl}");
    }

    private async Task<Dictionary<string, string>?> BuildGithubAuthEnvAsync(
        string workspace, string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var remote = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15), "remote", "get-url", "origin");
        var remoteUrl = remote.Code == 0 ? remote.Output.Trim() : "";
        if (!Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return null;
        var trimmed = token.Trim();
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{trimmed}"));
        RegisterSecret(trimmed);
        RegisterSecret(basic);
        // Passa credencial via GIT_CONFIG_COUNT (em memória de processo, sem gravar em .git/config nem args).
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = "credential.helper",
            ["GIT_CONFIG_VALUE_0"] = "",
            ["GIT_CONFIG_KEY_1"] = "http.https://github.com/.extraheader",
            ["GIT_CONFIG_VALUE_1"] = $"AUTHORIZATION: basic {basic}"
        };
    }

    private async Task<(int Code, string Output, string Error)> PushWithAuthAsync(
        string workspace, string branch, string? token, CancellationToken ct)
    {
        var extraEnv = await BuildGithubAuthEnvAsync(workspace, token, ct);
        var refspec = branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : $"refs/heads/{branch}";
        return await RunWithEnvAsync(git!, workspace, ct, TimeSpan.FromSeconds(60), extraEnv,
            "push", "-u", "origin", refspec);
    }

    private async Task EnsureOriginRemoteAsync(string workspace, string repoFullName, CancellationToken ct)
    {
        if (!IsValidGithubRepo(repoFullName))
            throw new InvalidOperationException("Nome do repositório GitHub inválido.");
        var existing = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15), "remote", "get-url", "origin");
        if (existing.Code == 0) return;
        var added = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "remote", "add", "origin", $"https://github.com/{repoFullName}.git");
        if (added.Code != 0)
            throw new InvalidOperationException($"Não foi possível configurar o remote origin: {Short(Sanitize(added.Error))}");
    }

    private GithubPublishOutcome Pending(StudioProject project, string slug, string action, string reason)
    {
        var safeReason = Short(Sanitize(reason));
        var updated = project with
        {
            // Sem remote privado confirmado, não afirmar GithubRepo nem GithubPrivate=true.
            GithubRepo = null,
            GithubUrl = null,
            GithubPrivate = false,
            GithubPendingSync = true,
            GithubLastError = safeReason
        };
        Log($"{slug}: {action} — {safeReason}");
        return new GithubPublishOutcome(updated, action, safeReason);
    }

    // ------------------------------------------------------------------
    // Verificação segura na abertura
    // ------------------------------------------------------------------

    /// <summary>
    /// Procura a raiz do repo Orbita-Studio subindo a partir de um caminho,
    /// ou usa ORBITA_REPO_PATH. Suporta .git diretório ou arquivo (worktree).
    /// Retorna null quando não há checkout local.
    /// </summary>
    public static string? FindRepositoryRoot(string startPath)
    {
        if (Environment.GetEnvironmentVariable("ORBITA_REPO_PATH") is { Length: > 0 } configured
            && HasGitMarker(configured))
            return Path.GetFullPath(configured);
        var gitExe = LocalTools.Locate("git");
        var dir = new DirectoryInfo(Path.GetFullPath(startPath));
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            if (!HasGitMarker(dir.FullName)) continue;
            if (gitExe != null)
            {
                var remote = RunSync(gitExe, dir.FullName, TimeSpan.FromSeconds(10), CancellationToken.None,
                    "remote", "get-url", "origin");
                if (remote.Code == 0 && remote.Output.Contains("Orbita-Studio", StringComparison.OrdinalIgnoreCase))
                    return dir.FullName;
            }
            // Checkout sem remote do Orbita-Studio: aceita se o nome da pasta for o repo.
            if (string.Equals(dir.Name, "Orbita-Studio", StringComparison.OrdinalIgnoreCase))
                return dir.FullName;
        }
        return null;
    }

    internal static bool HasGitMarker(string path)
    {
        var gitPath = Path.Combine(path, ".git");
        return Directory.Exists(gitPath) || File.Exists(gitPath);
    }

    /// <summary>
    /// Verificação de atualização de UM repo. Fail-closed: se qualquer checagem
    /// de estado falhar, aborta sem merge. Só faz fast-forward com working tree
    /// limpo (validado antes do fetch e revalidado imediatamente antes do merge).
    /// Com sujeira, divergência ou worktree de missão ativa, cria branch de
    /// backup apontando para o HEAD atual e NÃO mexe em nada (alterações não
    /// commitadas ficam apenas no working tree).
    /// </summary>
    public async Task<GithubStartupResult> CheckForUpdatesAsync(string repoPath, CancellationToken ct)
    {
        if (!AutoUpdateEnabled)
            return new GithubStartupResult(repoPath, "disabled", "Verificação desligada (ORBITA_AUTO_UPDATE=0).");
        if (git == null)
            return new GithubStartupResult(repoPath, "no-git", "Git não encontrado; abertura segue normal.");
        if (!HasGitMarker(repoPath))
            return new GithubStartupResult(repoPath, "no-repo", "Não é um repositório Git; abertura segue normal.");

        var currentRoot = repoPath;
        try
        {
            var top = await RunAsync(git, repoPath, ct, TimeSpan.FromSeconds(15),
                "rev-parse", "--show-toplevel");
            if (top.Code != 0 || string.IsNullOrWhiteSpace(top.Output))
                return new GithubStartupResult(repoPath, "no-repo", "Git não conseguiu ler o repositório.");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(top.Output.Trim()));
            currentRoot = root;

            var initial = await CheckCleanlinessAsync(root, ct);
            if (!initial.Ok)
            {
                var message = $"Não foi possível validar o estado do repositório ({initial.Error}); nenhum merge foi feito.";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "check-failed", message);
            }

            if (initial.DirtyReason != null)
            {
                var backup = await CreateBackupBranchAsync(root, ct);
                var message = $"Alterações locais detectadas ({initial.DirtyReason}). Nenhum merge/pull foi feito. " +
                    $"Branch '{backup}' criada apontando para o HEAD atual (alterações não commitadas continuam apenas no working tree).";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "dirty-backup", message, backup);
            }

            var fetchToken = await ResolveTokenAsync(ct);
            var fetchEnv = await BuildGithubAuthEnvAsync(root, fetchToken, ct);
            var fetch = await RunWithEnvAsync(git, root, ct, TimeSpan.FromSeconds(60), fetchEnv, "fetch", "origin", "--prune");
            if (fetch.Code != 0)
            {
                var message = "Sem acesso ao remote (rede ou remote ausente); abertura segue normal.";
                Log($"{root}: fetch falhou: {Short(Sanitize(fetch.Error, fetchToken))}");
                return new GithubStartupResult(root, "no-network", message);
            }

            var upstream = await RunAsync(git, root, ct, TimeSpan.FromSeconds(15),
                "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
            if (upstream.Code != 0)
                return new GithubStartupResult(root, "no-upstream",
                    "Sem branch de acompanhamento no remote; abertura segue normal.");

            var counts = await RunAsync(git, root, ct, TimeSpan.FromSeconds(15),
                "rev-list", "--left-right", "--count", "HEAD...@{u}");
            if (counts.Code != 0)
            {
                var err = Short(Sanitize(counts.Error));
                var message = $"Não foi possível comparar HEAD com o remote (rev-list falhou): {err}";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "unknown", message);
            }
            var parts = counts.Output.Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind)
                || ahead < 0 || behind < 0)
            {
                var message = "Não foi possível interpretar a contagem de commits entre HEAD e o remote.";
                Log($"{root}: {message} Saída: {Short(Sanitize(counts.Output))}");
                return new GithubStartupResult(root, "unknown", message);
            }

            if (ahead == 0 && behind == 0)
                return new GithubStartupResult(root, "up-to-date", "Já está atualizado com o remote.");
            if (ahead > 0 && behind == 0)
                return new GithubStartupResult(root, "ahead",
                    $"Há {ahead} commit(s) local(is) à frente do remote; nada foi enviado.", null, ahead, behind);
            if (ahead > 0 && behind > 0)
            {
                var backup = await CreateBackupBranchAsync(root, ct);
                var message = $"Histórico divergiu (local +{ahead}, remote +{behind}). Nenhum merge foi feito. " +
                    $"Branch '{backup}' criada apontando para o HEAD atual. Resolva manualmente.";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "diverged", message, backup, ahead, behind);
            }

            // Revalida sujeira e HEAD imediatamente antes do merge --ff-only (fail-closed).
            var recheck = await CheckCleanlinessAsync(root, ct);
            if (!recheck.Ok)
            {
                var message = $"Revalidação antes do merge falhou ({recheck.Error}); nenhum merge foi feito.";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "check-failed", message, null, ahead, behind);
            }
            if (recheck.DirtyReason != null)
            {
                var backup = await CreateBackupBranchAsync(root, ct);
                var message = $"Alterações locais detectadas antes do merge ({recheck.DirtyReason}). Nenhum merge/pull foi feito. " +
                    $"Branch '{backup}' criada apontando para o HEAD atual (alterações não commitadas continuam apenas no working tree).";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "dirty-backup", message, backup, ahead, behind);
            }
            if (!string.Equals(recheck.HeadSha, initial.HeadSha, StringComparison.Ordinal))
            {
                var backup = await CreateBackupBranchAsync(root, ct);
                var message = $"HEAD mudou durante a verificação; nenhum merge foi feito. Branch '{backup}' criada apontando para o HEAD atual.";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "dirty-backup", message, backup, ahead, behind);
            }

            var merge = await RunAsync(git, root, ct, TimeSpan.FromSeconds(60),
                "merge", "--ff-only", "@{u}");
            if (merge.Code != 0)
            {
                var backup = await CreateBackupBranchAsync(root, ct);
                var message = "Fast-forward não foi possível; nenhum merge foi feito. " +
                    $"Branch '{backup}' criada apontando para o HEAD atual. Resolva manualmente.";
                Log($"{root}: {message}");
                return new GithubStartupResult(root, "ff-failed", message, backup, ahead, behind);
            }
            var headSha = initial.HeadSha!;
            Log($"{root}: fast-forward aplicado ({behind} commit(s) do remote). HEAD anterior: {headSha[..Math.Min(7, headSha.Length)]}");
            return new GithubStartupResult(root, "fast-forwarded",
                $"Atualizado com {behind} commit(s) do remote (fast-forward).", null, ahead, behind);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var message = "Tempo limite excedido ao verificar atualizações; abertura segue normal.";
            Log($"{currentRoot}: {message}");
            return new GithubStartupResult(currentRoot, "timeout", message);
        }
    }

    private sealed record CleanlinessCheck(bool Ok, string? HeadSha, string? DirtyReason, string? Error);

    private async Task<CleanlinessCheck> CheckCleanlinessAsync(string root, CancellationToken ct)
    {
        var gitDir = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "rev-parse", "--path-format=absolute", "--git-dir");
        if (gitDir.Code != 0 || string.IsNullOrWhiteSpace(gitDir.Output))
            return new CleanlinessCheck(false, null, null, "rev-parse --git-dir falhou");
        var dir = gitDir.Output.Trim();
        var inProgress = DetectInProgressOperation(dir);

        var status = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "status", "--porcelain", "--untracked-files=normal");
        if (status.Code != 0)
            return new CleanlinessCheck(false, null, null, "git status falhou");

        var stash = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15), "stash", "list");
        if (stash.Code != 0)
            return new CleanlinessCheck(false, null, null, "git stash list falhou");

        var worktrees = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
            "worktree", "list", "--porcelain");
        if (worktrees.Code != 0)
            return new CleanlinessCheck(false, null, null, "git worktree list falhou");
        var worktreeCount = worktrees.Output.Split('\n')
            .Count(l => l.StartsWith("worktree ", StringComparison.Ordinal));
        if (worktreeCount < 1)
            return new CleanlinessCheck(false, null, null, "saída inválida de git worktree list");
        var linkedWorktrees = worktreeCount - 1;

        var head = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15), "rev-parse", "--verify", "HEAD");
        if (head.Code != 0 || string.IsNullOrWhiteSpace(head.Output))
            return new CleanlinessCheck(false, null, null, "rev-parse HEAD falhou");
        var headSha = head.Output.Trim();

        string? dirtyReason = null;
        if (inProgress != null) dirtyReason = inProgress;
        else if (linkedWorktrees > 0) dirtyReason = $"worktree de missão ativa ({linkedWorktrees})";
        else if (status.Output.Trim().Length > 0) dirtyReason = "working tree sujo";
        else if (stash.Output.Trim().Length > 0) dirtyReason = "stash presente";

        return new CleanlinessCheck(true, headSha, dirtyReason, null);
    }

    private static string? DetectInProgressOperation(string gitDir)
    {
        if (File.Exists(Path.Combine(gitDir, "MERGE_HEAD"))) return "merge em andamento";
        if (File.Exists(Path.Combine(gitDir, "REBASE_HEAD"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-apply"))) return "rebase em andamento";
        if (File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD"))) return "cherry-pick em andamento";
        if (File.Exists(Path.Combine(gitDir, "REVERT_HEAD"))) return "revert em andamento";
        if (Directory.Exists(Path.Combine(gitDir, "sequencer"))) return "sequencer Git em andamento";
        if (File.Exists(Path.Combine(gitDir, "BISECT_LOG"))) return "bisect em andamento";
        if (File.Exists(Path.Combine(gitDir, "index.lock"))) return "lock de outra operação Git";
        return null;
    }

    private async Task<string> CreateBackupBranchAsync(string root, CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        var stamp = now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        var name = $"orbita/local-{stamp}";
        var foundFree = false;
        for (var i = 1; i <= 9; i++)
        {
            var candidate = i == 1 ? $"orbita/local-{stamp}" : $"orbita/local-{stamp}-{i}";
            var check = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15),
                "show-ref", "--verify", "--quiet", $"refs/heads/{candidate}");
            if (check.Code != 0)
            {
                name = candidate;
                foundFree = true;
                break;
            }
        }
        if (!foundFree)
            name = $"orbita/local-{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";
        var created = await RunAsync(git!, root, ct, TimeSpan.FromSeconds(15), "branch", name, "HEAD");
        return created.Code == 0 ? name : $"orbita/local-{stamp} (não criada: {Short(Sanitize(created.Error))})";
    }

    // ------------------------------------------------------------------
    // Auxiliares de workspace, .gitignore, processo e rede
    // ------------------------------------------------------------------

    internal static void EnsureGitignore(string workspace)
    {
        var path = Path.Combine(workspace, ".gitignore");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, DefaultGitignore, new UTF8Encoding(false));
            return;
        }
        var existing = File.ReadAllText(path);
        var lines = existing.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var existingSet = new HashSet<string>(lines, StringComparer.Ordinal);

        var toAppend = new List<string>();
        foreach (var rule in DefaultGitignore.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!existingSet.Contains(rule))
                toAppend.Add(rule);
        }

        // Garante que .env e .env.* não estejam anulados por uma regra de negação posterior (ex.: !.env).
        var envProtected = IsPatternEffective(lines, ".env", line =>
            string.Equals(line, "!.env", StringComparison.Ordinal));
        if (!envProtected && !toAppend.Contains(".env", StringComparer.Ordinal))
            toAppend.Add(".env");

        var envGlobProtected = IsPatternEffective(lines, ".env.*", line =>
            line.StartsWith("!.env.", StringComparison.Ordinal)
            && !string.Equals(line, "!.env.example", StringComparison.Ordinal));
        if (!envGlobProtected)
        {
            if (!toAppend.Contains(".env.*", StringComparer.Ordinal))
                toAppend.Add(".env.*");
            if (!toAppend.Contains("!.env.example", StringComparer.Ordinal))
                toAppend.Add("!.env.example");
        }
        else if (toAppend.Contains(".env.*", StringComparer.Ordinal)
            && !toAppend.Contains("!.env.example", StringComparer.Ordinal))
        {
            toAppend.Add("!.env.example");
        }

        if (toAppend.Count > 0)
        {
            var prefix = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "";
            File.AppendAllText(path, prefix + string.Join('\n', toAppend) + "\n", new UTF8Encoding(false));
        }
    }

    private static bool IsPatternEffective(string[] lines, string rule, Func<string, bool> isNegation)
    {
        var lastRule = -1;
        var lastNegation = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.Equals(lines[i], rule, StringComparison.Ordinal)) lastRule = i;
            else if (isNegation(lines[i])) lastNegation = i;
        }
        return lastRule >= 0 && lastRule > lastNegation;
    }

    private sealed record WorkspaceRootCheck(bool Ok, bool IsExistingRepo, string Action, string? Error);

    private async Task<WorkspaceRootCheck> CheckWorkspaceRepoRootAsync(string workspace, CancellationToken ct)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var top = await RunAsync(git!, folder, ct, TimeSpan.FromSeconds(15), "rev-parse", "--show-toplevel");
        if (top.Code == 0 && !string.IsNullOrWhiteSpace(top.Output))
        {
            var repoRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(top.Output.Trim()));
            var sameRoot = string.Equals(repoRoot, folder,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (!sameRoot)
            {
                return new WorkspaceRootCheck(false, false, "subfolder-blocked",
                    "A pasta do projeto é subpasta de outro repositório Git; publicação abortada.");
            }
            return new WorkspaceRootCheck(true, true, "ok", null);
        }

        // Fail-closed: erro ao iniciar git, pasta com .git ilegível, ou qualquer diretório pai contendo .git
        // (ex.: repo pai com dubious ownership) aborta sem inicializar nem publicar.
        if (top.Code == -1)
        {
            return new WorkspaceRootCheck(false, false, "pending",
                $"Não foi possível executar Git na pasta: {Short(Sanitize(top.Error))}");
        }

        if (HasGitMarker(folder))
        {
            return new WorkspaceRootCheck(false, false, "pending",
                $"Não foi possível ler o repositório Git da pasta: {Short(Sanitize(top.Error))}");
        }

        for (var parent = Directory.GetParent(folder); parent != null; parent = parent.Parent)
        {
            if (HasGitMarker(parent.FullName))
            {
                return new WorkspaceRootCheck(false, false, "subfolder-blocked",
                    "A pasta do projeto é subpasta de outro repositório Git; publicação abortada.");
            }
        }

        if (top.Error.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase))
        {
            return new WorkspaceRootCheck(false, false, "pending",
                $"Repositório Git bloqueado por dubious ownership: {Short(Sanitize(top.Error))}");
        }

        return new WorkspaceRootCheck(true, false, "ok", null);
    }

    internal async Task InitAndCommitAsync(string workspace, CancellationToken ct)
    {
        var rootCheck = await CheckWorkspaceRepoRootAsync(workspace, ct);
        if (!rootCheck.Ok)
            throw new InvalidOperationException(rootCheck.Error);

        if (!rootCheck.IsExistingRepo)
        {
            var init = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(30),
                "init", "--initial-branch=main");
            if (init.Code != 0)
                throw new InvalidOperationException($"Falha ao inicializar Git: {Short(Sanitize(init.Error))}");
        }

        // Inspeciona arquivos já staged e rastreados antes de tocar no index: aborta se houver .env ou token/chave.
        var preStatus = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "status", "--porcelain=v1", "-z", "--untracked-files=no");
        if (preStatus.Code != 0)
            throw new InvalidOperationException($"Não foi possível verificar o status do Git: {Short(Sanitize(preStatus.Error))}");
        if (FindStagedEnvSecret(preStatus.Output) is { } envFile)
            throw new InvalidOperationException($"Arquivo sensível '{envFile}' está na área de stage; publicação abortada para não vazar segredos.");

        if (rootCheck.IsExistingRepo)
        {
            var tracked = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15), "ls-files", "-z");
            if (tracked.Code != 0)
                throw new InvalidOperationException($"Não foi possível listar arquivos rastreados do Git: {Short(Sanitize(tracked.Error))}");
            if (FindTrackedEnvSecret(tracked.Output) is { } trackedSecret)
                throw new InvalidOperationException($"Arquivo sensível '{trackedSecret}' já está rastreado no Git; publicação abortada para não vazar segredos.");
        }

        var add = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(30), "add", "--", ".gitignore");
        if (add.Code != 0)
            throw new InvalidOperationException($"Não foi possível adicionar .gitignore ao stage: {Short(Sanitize(add.Error))}");

        // Commita SOMENTE .gitignore (--only) para nunca commitar arquivos já staged pelo usuário.
        var gitignoreDiff = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "diff", "--cached", "--quiet", "--", ".gitignore");
        if (gitignoreDiff.Code == 1)
        {
            var commit = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(30),
                "commit", "--no-gpg-sign", "--only", "-m", "Criar projeto no Orbita Studio", "--", ".gitignore");
            if (commit.Code != 0)
                throw new InvalidOperationException($"Não foi possível criar o commit inicial: {Short(Sanitize(commit.Error))}");
        }
        else if (gitignoreDiff.Code != 0)
        {
            throw new InvalidOperationException($"Falha ao verificar alterações staged em .gitignore: {Short(Sanitize(gitignoreDiff.Error))}");
        }

        var headCheck = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15),
            "rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        if (headCheck.Code != 0)
            throw new InvalidOperationException("O repositório ainda não possui commit inicial válido para push.");
    }

    internal static string? FindStagedEnvSecret(string porcelainZOutput)
    {
        if (string.IsNullOrEmpty(porcelainZOutput)) return null;
        var entries = porcelainZOutput.Split('\0');
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4) continue;
            var x = entry[0];
            var y = entry[1];
            var path = entry[3..];
            if (x is 'R' or 'C' || y is 'R' or 'C') i++;
            if (x is not (' ' or '?' or '!' or 'D') && IsEnvSecretPath(path))
                return path;
        }
        return null;
    }

    internal static string? FindTrackedEnvSecret(string lsFilesZOutput)
    {
        if (string.IsNullOrEmpty(lsFilesZOutput)) return null;
        foreach (var path in lsFilesZOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsEnvSecretPath(path)) return path;
        }
        return null;
    }

    internal static bool IsEnvSecretPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        if (string.Equals(name, ".env", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, ".env.example", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(name, ".token", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".tokens", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".secrets", StringComparison.OrdinalIgnoreCase)) return true;
        return name.EndsWith(".token", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase);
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

    private async Task<string?> GetGhLoginAsync(CancellationToken ct)
    {
        if (gh == null) return null;
        var result = await RunAsync(gh, Directory.GetCurrentDirectory(), ct, TimeSpan.FromSeconds(15),
            "api", "user");
        if (result.Code != 0 || string.IsNullOrWhiteSpace(result.Output)) return null;
        try
        {
            var json = JsonNode.Parse(result.Output);
            return json?["login"] is JsonValue value && value.TryGetValue<string>(out var login)
                && !string.IsNullOrWhiteSpace(login) ? login.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    internal sealed record RepoCreateResult(
        bool Ok, bool IsPrivate, bool PublicBlocked, string? Repo, string? Url, string? Error);

    private async Task<RepoCreateResult> CreateWithGhAsync(string slug, string workspace, CancellationToken ct)
    {
        // Sem --confirm (inválido no gh atual) e sem --push (o push único ocorre após validar privacidade).
        var result = await RunAsync(gh!, workspace, ct, TimeSpan.FromSeconds(60),
            "repo", "create", slug, "--private", "--source", workspace, "--remote", "origin");

        var combined = result.Output + "\n" + result.Error;
        var alreadyExists = result.Code != 0
            && combined.Contains("already exists", StringComparison.OrdinalIgnoreCase);

        if (result.Code == 0 || alreadyExists)
        {
            // Descobre o owner via `gh api user` (ou via remote origin recém-criado); nunca hardcoded.
            var owner = await GetGhLoginAsync(ct);
            string? targetRepo = !string.IsNullOrWhiteSpace(owner) ? $"{owner}/{slug}" : null;
            if (targetRepo == null && result.Code == 0)
            {
                var remote = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15), "remote", "get-url", "origin");
                if (remote.Code == 0) targetRepo = ParseGithubRepo(remote.Output.Trim());
            }

            if (string.IsNullOrWhiteSpace(targetRepo))
                return new RepoCreateResult(false, false, false, null, null,
                    "Não foi possível descobrir o usuário autenticado no gh (gh api user).");

            var view = await ViewRepoWithGhAsync(targetRepo, workspace, ct);
            if (!view.Verified)
            {
                if (result.Code == 0)
                    _ = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15), "remote", "remove", "origin");
                return new RepoCreateResult(false, false, false, null, null,
                    view.Error ?? "Não foi possível confirmar os metadados do repositório via gh.");
            }

            if (!view.IsPrivate)
            {
                if (result.Code == 0)
                    _ = await RunAsync(git!, workspace, ct, TimeSpan.FromSeconds(15), "remote", "remove", "origin");
                return new RepoCreateResult(false, false, true, view.FullName, view.HtmlUrl,
                    "Repositório existente no GitHub é PÚBLICO; push abortado.");
            }

            return new RepoCreateResult(true, true, false, view.FullName, view.HtmlUrl, null);
        }

        return new RepoCreateResult(false, false, false, null, null, Short(Sanitize(combined)));
    }

    private sealed record RepoPrivacyCheck(
        bool Verified, bool IsPrivate, string? FullName, string? HtmlUrl, string? Error);

    private async Task<RepoPrivacyCheck> ViewRepoWithGhAsync(
        string repoFullName, string workingDirectory, CancellationToken ct)
    {
        if (gh == null) return new RepoPrivacyCheck(false, false, null, null, "gh indisponível.");
        var view = await RunAsync(gh, workingDirectory, ct, TimeSpan.FromSeconds(15),
            "repo", "view", repoFullName, "--json", "nameWithOwner,url,isPrivate");
        if (view.Code != 0)
            return new RepoPrivacyCheck(false, false, null, null,
                Short(Sanitize(string.IsNullOrWhiteSpace(view.Error) ? view.Output : view.Error)));
        try
        {
            var json = JsonNode.Parse(view.Output);
            var nameWithOwner = json?["nameWithOwner"] is JsonValue nv && nv.TryGetValue<string>(out var n)
                ? n.Trim() : null;
            var url = json?["url"] is JsonValue uv && uv.TryGetValue<string>(out var u)
                ? u.Trim() : null;
            if (json?["isPrivate"] is not JsonValue pv || !pv.TryGetValue<bool>(out var isPrivate))
                return new RepoPrivacyCheck(false, false, null, null, "Resposta de gh repo view sem campo isPrivate.");
            if (string.IsNullOrWhiteSpace(nameWithOwner))
                return new RepoPrivacyCheck(false, false, null, null, "Resposta de gh repo view sem nameWithOwner.");
            url = string.IsNullOrWhiteSpace(url) ? $"https://github.com/{nameWithOwner}" : url;
            return new RepoPrivacyCheck(true, isPrivate, nameWithOwner, url, null);
        }
        catch (JsonException)
        {
            return new RepoPrivacyCheck(false, false, null, null, "Resposta JSON inválida de gh repo view.");
        }
    }

    private async Task<RepoPrivacyCheck> VerifyGithubRepoPrivateAsync(
        string repoFullName, string? token, CancellationToken ct)
    {
        if (!IsValidGithubRepo(repoFullName))
            return new RepoPrivacyCheck(false, false, null, null, "Nome do repositório GitHub inválido.");

        if (gh != null && await GhAuthenticatedAsync(ct))
        {
            var ghView = await ViewRepoWithGhAsync(repoFullName, Directory.GetCurrentDirectory(), ct);
            if (ghView.Verified) return ghView;
        }

        token ??= await ResolveTokenAsync(ct);
        if (token == null)
            return new RepoPrivacyCheck(false, false, null, null,
                "Sem gh autenticado e sem token para confirmar se o repositório é privado.");

        try
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, $"{apiBaseUrl}/repos/{repoFullName}");
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            get.Headers.UserAgent.ParseAdd("Orbita-Studio");
            get.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(get, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return new RepoPrivacyCheck(false, false, null, null,
                    Short(Sanitize($"GitHub API {(int)response.StatusCode}: {body}", token)));

            var parsed = ParseApiRepoJson(body);
            if (!parsed.Valid)
                return new RepoPrivacyCheck(false, false, null, null, parsed.Error);
            return new RepoPrivacyCheck(true, parsed.IsPrivate, parsed.FullName, parsed.HtmlUrl, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new RepoPrivacyCheck(false, false, null, null, Short(Sanitize(error.Message, token)));
        }
    }

    internal async Task<string?> ResolveTokenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Environment.GetEnvironmentVariable("ORBITA_GITHUB_TOKEN") is { Length: > 0 } envToken)
        {
            var trimmed = envToken.Trim();
            if (trimmed.Length > 0)
            {
                RegisterSecret(trimmed);
                return trimmed;
            }
        }
        if (gh == null) return null;
        try
        {
            var result = await RunAsync(gh, Directory.GetCurrentDirectory(), ct, TimeSpan.FromSeconds(15),
                "auth", "token");
            var token = result.Code == 0 ? result.Output.Trim() : "";
            if (token.Length > 0)
            {
                RegisterSecret(token);
                return token;
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or OperationCanceledException)
        {
            return null;
        }
    }

    internal async Task<RepoCreateResult> CreateWithApiAsync(
        string slug, string token, CancellationToken ct)
    {
        RegisterSecret(token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{apiBaseUrl}/user/repos");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("Orbita-Studio");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Content = JsonContent.Create(new
            {
                name = slug,
                @private = true,
                description = "Projeto criado no Orbita Studio."
            });
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                var parsed = ParseApiRepoJson(body);
                if (!parsed.Valid)
                    return new RepoCreateResult(false, false, false, null, null, parsed.Error);
                if (!parsed.IsPrivate)
                    return new RepoCreateResult(false, false, true, parsed.FullName, parsed.HtmlUrl,
                        "Repositório retornado pela API do GitHub não é privado; push abortado.");
                return new RepoCreateResult(true, true, false, parsed.FullName, parsed.HtmlUrl, null);
            }
            if ((int)response.StatusCode == 422)
            {
                // Repo já existe: descobre o owner via /user e lê o repo para confirmar privacidade.
                var owner = await GetGithubLoginAsync(token, ct);
                if (!string.IsNullOrWhiteSpace(owner))
                {
                    using var get = new HttpRequestMessage(HttpMethod.Get,
                        $"{apiBaseUrl}/repos/{owner}/{slug}");
                    get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    get.Headers.UserAgent.ParseAdd("Orbita-Studio");
                    get.Headers.Accept.ParseAdd("application/vnd.github+json");
                    using var got = await http.SendAsync(get, ct);
                    var gotBody = await got.Content.ReadAsStringAsync(ct);
                    if (got.IsSuccessStatusCode)
                    {
                        var parsed = ParseApiRepoJson(gotBody);
                        if (!parsed.Valid)
                            return new RepoCreateResult(false, false, false, null, null, parsed.Error);
                        if (!parsed.IsPrivate)
                            return new RepoCreateResult(false, false, true, parsed.FullName, parsed.HtmlUrl,
                                "Repositório existente no GitHub é PÚBLICO; push abortado.");
                        return new RepoCreateResult(true, true, false, parsed.FullName, parsed.HtmlUrl, null);
                    }
                    return new RepoCreateResult(false, false, false, null, null,
                        Short(Sanitize($"GitHub API {(int)got.StatusCode}: {gotBody}", token)));
                }
            }
            return new RepoCreateResult(false, false, false, null, null,
                Short(Sanitize($"GitHub API {(int)response.StatusCode}: {body}", token)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new RepoCreateResult(false, false, false, null, null, Short(Sanitize(error.Message, token)));
        }
    }

    private static (bool Valid, string? FullName, string? HtmlUrl, bool IsPrivate, string? Error) ParseApiRepoJson(string body)
    {
        try
        {
            var json = JsonNode.Parse(body);
            var fullName = json?["full_name"] is JsonValue fn && fn.TryGetValue<string>(out var s) ? s.Trim() : null;
            var htmlUrl = json?["html_url"] is JsonValue hu && hu.TryGetValue<string>(out var u) ? u.Trim() : null;
            if (string.IsNullOrWhiteSpace(fullName))
                return (false, null, null, false, "Resposta da API do GitHub sem full_name.");
            if (json?["private"] is not JsonValue pv || !pv.TryGetValue<bool>(out var isPrivate))
                return (false, null, null, false, "Resposta da API do GitHub sem campo private.");
            htmlUrl = string.IsNullOrWhiteSpace(htmlUrl) ? $"https://github.com/{fullName}" : htmlUrl;
            return (true, fullName, htmlUrl, isPrivate, null);
        }
        catch (JsonException)
        {
            return (false, null, null, false, "Resposta JSON inválida da API do GitHub.");
        }
    }

    private async Task<string?> GetGithubLoginAsync(string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{apiBaseUrl}/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("Orbita-Studio");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            return json?["login"] is JsonValue val && val.TryGetValue<string>(out var login)
                && !string.IsNullOrWhiteSpace(login) ? login.Trim() : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    internal static string? ParseGithubRepo(string remoteUrl)
    {
        // https://github.com/owner/repo(.git), ssh://git@github.com/owner/repo(.git) ou git@github.com:owner/repo(.git)
        var clean = remoteUrl.Trim().TrimEnd('/');
        string? path = null;
        if (clean.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
        {
            path = clean["git@github.com:".Length..];
        }
        else if (Uri.TryCreate(clean, UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            path = uri.AbsolutePath.Trim('/');
        }
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;
        if (!IsValidGithubSegment(parts[0]) || !IsValidGithubSegment(parts[1]))
            return null;
        return $"{parts[0]}/{parts[1]}";
    }

    internal static bool IsValidGithubRepo(string? repoFullName)
    {
        if (string.IsNullOrWhiteSpace(repoFullName)) return false;
        var parts = repoFullName.Trim().Split('/');
        return parts.Length == 2 && IsValidGithubSegment(parts[0]) && IsValidGithubSegment(parts[1]);
    }

    private static bool IsValidGithubSegment(string segment)
        => segment is not ("." or "..") && GithubSegmentPattern().IsMatch(segment);

    private static string Short(string text)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 200 ? clean[..200] : clean;
    }

    internal static void RegisterSecret(string? secret)
    {
        var trimmed = secret?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length < 6) return;
        lock (SecretsGate) KnownSecrets.Add(trimmed);
    }

    public static string Sanitize(string? text, params string?[] extraSecrets)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var result = text;

        // Nunca deixar tokens de env (ORBITA_GITHUB_TOKEN, GH_TOKEN, GITHUB_TOKEN), token de gh auth token
        // ou credenciais de URL/headers vazarem em logs ou projeto.json.
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var envName in new[] { "ORBITA_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" })
        {
            if (Environment.GetEnvironmentVariable(envName) is { Length: > 0 } envVal)
            {
                var trimmedEnv = envVal.Trim();
                if (trimmedEnv.Length >= 6) secrets.Add(trimmedEnv);
            }
        }

        lock (SecretsGate)
        {
            foreach (var secret in KnownSecrets)
                if (secret.Length >= 6) secrets.Add(secret);
        }

        foreach (var extra in extraSecrets)
        {
            var trimmed = extra?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && trimmed.Length >= 6)
                secrets.Add(trimmed);
        }

        // Substitui do mais longo para o mais curto (incluindo forma URL-encoded) para não deixar fragmentos.
        var ordered = secrets.OrderByDescending(s => s.Length).ToArray();
        foreach (var secret in ordered)
        {
            result = result.Replace(secret, "[token]", StringComparison.Ordinal);
            var escaped = Uri.EscapeDataString(secret);
            if (!string.Equals(escaped, secret, StringComparison.Ordinal))
                result = result.Replace(escaped, "[token]", StringComparison.OrdinalIgnoreCase);
        }

        result = RemoteUrlCredentials().Replace(result, "$1[credenciais]@");
        result = SshUrlPasswordCredentials().Replace(result, "$1[credenciais]@");
        result = XAccessTokenPattern().Replace(result, "$1[token]");
        result = AuthorizationHeaderSecret().Replace(result, "$1[token]");
        result = GithubTokenPattern().Replace(result, "[token]");
        return result;
    }

    private Task<(int Code, string Output, string Error)> RunAsync(
        string program, string workspace, CancellationToken ct, TimeSpan timeout, params string[] args)
        => RunWithEnvAsync(program, workspace, ct, timeout, null, args);

    private async Task<(int Code, string Output, string Error)> RunWithEnvAsync(
        string program, string workspace, CancellationToken ct, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? extraEnv, params string[] args)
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
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        if (extraEnv != null)
        {
            foreach (var key in start.Environment.Keys
                .Where(k => k.StartsWith("GIT_CONFIG_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            foreach (var pair in extraEnv)
                start.Environment[pair.Key] = pair.Value;
        }
        if (program == git)
        {
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.name=Orbita Studio");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.email=orbita@localhost");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("core.hooksPath=/dev/null");
        }
        foreach (var argument in args) start.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception error)
        {
            return (-1, "", $"Não foi possível iniciar {Path.GetFileName(program)}: {error.Message}");
        }
        if (process == null)
            return (-1, "", $"Não foi possível iniciar {Path.GetFileName(program)}.");

        using (process)
        {
            Task<string>? output = null;
            Task<string>? error = null;
            try
            {
                output = process.StandardOutput.ReadToEndAsync(linked.Token);
                error = process.StandardError.ReadToEndAsync(linked.Token);
                await process.WaitForExitAsync(linked.Token);
                return (process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(killWait.Token); }
                catch (OperationCanceledException) { }
                if (output != null) _ = output.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (error != null) _ = error.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
        }
    }

    internal static (int Code, string Output, string Error) RunSync(
        string program, string workspace, TimeSpan timeout, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        foreach (var argument in args) start.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception error)
        {
            return (-1, "", $"Não foi possível iniciar {Path.GetFileName(program)}: {error.Message}");
        }
        if (process == null)
            return (-1, "", $"Não foi possível iniciar {Path.GetFileName(program)}.");

        using (process)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            using var registration = linked.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            });

            // Lê stdout e stderr em paralelo para evitar deadlock de buffer de pipe.
            var outputTask = Task.Run(() =>
            {
                try { return process.StandardOutput.ReadToEnd(); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return ""; }
            });
            var errorTask = Task.Run(() =>
            {
                try { return process.StandardError.ReadToEnd(); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return ""; }
            });

            var maxWaitMs = (int)Math.Min(Math.Max(timeout.TotalMilliseconds, 100) + 5000, int.MaxValue);
            var exited = process.WaitForExit(maxWaitMs);
            if (!exited)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
            Task.WaitAll([outputTask, errorTask], TimeSpan.FromSeconds(2));

            if (linked.IsCancellationRequested || !exited)
            {
                ct.ThrowIfCancellationRequested();
                return (-1, "", "Tempo limite excedido ao executar processo.");
            }

            var output = outputTask.IsCompletedSuccessfully ? outputTask.Result : "";
            var error = errorTask.IsCompletedSuccessfully ? errorTask.Result : "";
            return (process.ExitCode, output, error);
        }
    }
}
