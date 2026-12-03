using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orbita.Core;
using Orbita.Engine;
using Orbita.Pool;

// Testes nunca criam repo real no GitHub: o auto-publish fica desligado
// aqui. A publicação real é testada manualmente no Windows (docs/GITHUB_AUTO_PUBLISH.md).
Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", "0");
Environment.SetEnvironmentVariable("ORBITA_AUTO_UPDATE", "1");

if (args.Contains("acp")) { await Fixture(); return; }

var root = Directory.CreateTempSubdirectory("orbita-test-");
try
{
    var store = new StudioFiles(root.FullName);
    var project = await store.CreateProjectAsync("Projeto de ensaio", null);
    store.WriteProjectFile(project.Id, "SPEC.md", "# Escopo de teste");
    Check(new StudioFiles(root.FullName).ReadProjectFile(project.Id, "SPEC.md") == "# Escopo de teste", "contexto reaberto");
    var git = new GitSnapshotService(store);
    var id = StudioFiles.NewId();
    var mission = await git.CreateWorktreeAsync(project, id, Path.Combine(store.MissionPath(id), "workspace"), "Missão de ensaio", default);
    store.Save(mission, checkpoint: true);
    store.Append(id, "estado", "Criada");
    Check(new StudioFiles(root.FullName).EventsAfter(id, 0).Count == 1, "eventos persistidos");
    await Task.WhenAll(Task.Run(() =>
    {
        for (var i = 0; i < 40; i++) store.Save(mission);
    }), Task.Run(() =>
    {
        for (var i = 0; i < 80; i++) Check(store.Get(id).Id == id, "leitura concorrente com checkpoint");
    }));

    Environment.SetEnvironmentVariable("ORBITA_AGY_PATH", Environment.ProcessPath);
    var engine = new AntigravityEngine();
    var events = new List<AgentEvent>();
    ValueTask Record(AgentEvent entry) { events.Add(entry); return ValueTask.CompletedTask; }
    var chat = await engine.RunAsync(new(mission.Workspace, "Planeje uma soma", false, null, "neon"), Record, default);
    var output = Path.Combine(mission.Workspace, "soma.mjs");
    Check(!File.Exists(output), "modo conversa não altera worktree");
    var result = await engine.RunAsync(new(mission.Workspace, "Planeje, implemente", true, chat.SessionId, "neon"), Record, default);
    Check(result.SessionId == chat.SessionId && result.NeedsUser == null && File.Exists(output), "ACP retoma e edita via CLI de teste");
    Check(events.Any(entry => entry.Text == "CLI de ensaio · auto com sandbox"), "auto do ACP escolhido antes de accept-edits");
    Check(events.Any(entry => entry.Kind == "plano") && events.Any(entry => entry.Text == "Teste Node passou"), "eventos reais do CLI de teste");
    Check(!File.Exists(Path.Combine(project.Workspace, "soma.mjs")), "pasta original isolada");
    var after = await git.CaptureAsync(mission, "Final", default);
    Check(after != mission.Baseline && (await git.DiffAsync(mission, default)).Diff.Contains("soma.mjs"), "diff Git");
    _ = await git.RestoreAsync(mission, default);
    Check(!File.Exists(output) && (await git.DiffAsync(mission, default)).Diff.Length == 0, "reversão com histórico");

    events.Clear();
    _ = await engine.RunAsync(new(mission.Workspace, "Planeje uma soma", false, chat.SessionId, "neon", FullAccess: true), Record, default);
    Check(events.Any(entry => entry.Text == "CLI de ensaio · plan com sandbox"), "conversa mantém sandbox mesmo com permissão total selecionada");
    events.Clear();
    var full = await engine.RunAsync(new(mission.Workspace, "Planeje, implemente", true, chat.SessionId, "neon", FullAccess: true), Record, default);
    Check(full.NeedsUser == null && events.Any(entry => entry.Text == "CLI de ensaio · permissão total") &&
        events.Any(entry => entry.Text == "Modo de execução · accept-edits"), "permissão total sai do modo de planejamento");
    events.Clear();
    var continued = await engine.RunAsync(new(mission.Workspace, "Aprovação de ensaio", true, chat.SessionId, "neon", FullAccess: true), Record, default);
    Check(continued.NeedsUser == null && events.Any(entry => entry.Text == "Plano registrado. Execução retomada automaticamente.") &&
        events.Any(entry => entry.Text == "Teste Node passou"), "pede o plano e continua automaticamente na mesma sessão");
    var blocked = await engine.RunAsync(new(mission.Workspace, "Intervenção de ensaio", true, chat.SessionId, "neon"), Record, default);
    Check(blocked.NeedsUser == "informe o nome de teste.", "intervenção reconhecida com texto em fragmentos ACP");
    var verification = await engine.RunAsync(new(mission.Workspace, "Ensaio de verificação do Google", false, chat.SessionId, "neon"), Record, default);
    Check(verification.VerificationRequired, "verificação do Google reconhecida mesmo em conversa");
    try { await engine.RunAsync(new(mission.Workspace, "Pedido", false, null, "opus"), Record, default); throw new Exception("Opus indisponível deveria falhar"); }
    catch (StudioException e) { Check(e.Message.Contains("opus", StringComparison.OrdinalIgnoreCase), "modelo restrito é reportado"); }

    var now = DateTimeOffset.UtcNow;
    var low = new QuotaFamily(new(7, now.AddHours(2)), new(83, now.AddDays(3)));
    var high = new QuotaFamily(new(89, now.AddHours(3)), new(91, now.AddDays(4)));
    var account = new QuotaAccount("a", "Conta A", "a@example.test", low, high, 0, 0, 0, true);
    var quotas = new QuotaPolicy();
    Check(!quotas.IsReady(account, true, 10, now) && quotas.IsReady(account, false, 10, now), "cotas independentes por família");
    Check(quotas.IsReady(account, true, 10, now.AddHours(3)), "renovação encerra reserva");

    // --- GitHub auto-publish: slug, compat e sync seguro na abertura ---
    Check(GithubPublisher.Slugify("Atlas v3 — Piloto") == "atlas-v3-piloto", "slug sem acento/espaço");
    Check(GithubPublisher.Slugify("Ação & Café!") == "acao-cafe", "slug limpa símbolo");
    Check(GithubPublisher.Slugify("") == "projeto-orbita", "slug vazio tem padrão");
    Check(!project.GithubPendingSync && project.GithubRepo == null, "criação com sync desligado não marca pendência");
    // projeto.json antigo (só os 4 campos) continua lendo com padrão sem GitHub.
    var projectDir = Directory.EnumerateDirectories(Path.Combine(root.FullName, "orbita", "projetos"))
        .Single(d => File.Exists(Path.Combine(d, "projeto.json")));
    File.WriteAllText(Path.Combine(projectDir, "projeto.json"),
        JsonSerializer.Serialize(new { id = project.Id, name = project.Name, workspace = project.Workspace, managed = true }, StudioFiles.Json));
    var legacy = new StudioFiles(root.FullName).Projects().Single(p => p.Id == project.Id);
    Check(legacy.GithubRepo == null && !legacy.GithubPrivate && !legacy.GithubPendingSync, "projeto.json antigo compatível");

    var ghRoot = Directory.CreateTempSubdirectory("orbita-github-test-");
    try
    {
        var remote = Path.Combine(ghRoot.FullName, "remote.git");
        Check(Git(ghRoot.FullName, "init", "--bare", "--initial-branch=main", remote).Code == 0, "remote bare de ensaio");
        var local = Path.Combine(ghRoot.FullName, "local");
        Directory.CreateDirectory(local);
        Check(Git(local, "init", "--initial-branch=main").Code == 0, "repo local de ensaio");
        File.WriteAllText(Path.Combine(local, "a.txt"), "v1\n");
        Git(local, "add", "-A"); Check(Git(local, "commit", "-m", "v1").Code == 0, "commit inicial de ensaio");
        Git(local, "remote", "add", "origin", remote);
        Check(Git(local, "push", "-u", "origin", "main").Code == 0, "push inicial de ensaio");
        // O remote avança por outro clone.
        var other = Path.Combine(ghRoot.FullName, "other");
        Check(Git(ghRoot.FullName, "clone", remote, other).Code == 0, "clone de ensaio");
        File.WriteAllText(Path.Combine(other, "b.txt"), "remoto\n");
        Git(other, "add", "-A"); Git(other, "commit", "-m", "v2"); Git(other, "push");
        // Edição local não commitada: não pode haver merge nem pull.
        File.WriteAllText(Path.Combine(local, "a.txt"), "v1-editada\n");
        var publisher = new GithubPublisher(Path.Combine(ghRoot.FullName, "github-sync.log"));
        var dirty = await publisher.CheckForUpdatesAsync(local, default);
        Check(dirty.Status == "dirty-backup" && dirty.BackupBranch?.StartsWith("orbita/local-") == true, "sujo cria backup e não mescla");
        Check(File.ReadAllText(Path.Combine(local, "a.txt")) == "v1-editada\n", "edição local intacta após abertura");
        Check(!File.Exists(Path.Combine(local, "b.txt")), "sem fast-forward com sujeira");
        Check(Git(local, "branch", "--list", "orbita/local-*").Output.Contains(dirty.BackupBranch!), "branch de backup existe");
        // Commit da edição + remote à frente = divergiu: também não mescla.
        Git(local, "add", "-A"); Git(local, "commit", "-m", "edicao");
        var diverged = await publisher.CheckForUpdatesAsync(local, default);
        Check(diverged.Status == "diverged" && diverged.BackupBranch?.StartsWith("orbita/local-") == true, "divergência não mescla");
        Check(!File.Exists(Path.Combine(local, "b.txt")), "sem merge na divergência");
        // Repo limpo e atrás do remote: só fast-forward.
        var advancer = Path.Combine(ghRoot.FullName, "advancer");
        Check(Git(ghRoot.FullName, "clone", remote, advancer).Code == 0, "clone avançador");
        File.WriteAllText(Path.Combine(advancer, "c.txt"), "v3\n");
        Git(advancer, "add", "-A"); Git(advancer, "commit", "-m", "v3"); Git(advancer, "push");
        var ff = await publisher.CheckForUpdatesAsync(other, default);
        Check(ff.Status == "fast-forwarded" && File.Exists(Path.Combine(other, "c.txt")), "limpo e atrás faz fast-forward");
        Check(File.Exists(Path.Combine(ghRoot.FullName, "github-sync.log")), "log de sync escrito");

        // --- Item 8: REVERT_HEAD, BISECT_LOG e .git como arquivo (worktree) ---
        File.WriteAllText(Path.Combine(other, ".git", "REVERT_HEAD"), "deadbeef\n");
        var revertDirty = await publisher.CheckForUpdatesAsync(other, default);
        Check(revertDirty.Status == "dirty-backup", "REVERT_HEAD detectado como operação em andamento");
        File.Delete(Path.Combine(other, ".git", "REVERT_HEAD"));

        File.WriteAllText(Path.Combine(other, ".git", "BISECT_LOG"), "# bisect\n");
        var bisectDirty = await publisher.CheckForUpdatesAsync(other, default);
        Check(bisectDirty.Status == "dirty-backup", "BISECT_LOG detectado como operação em andamento");
        File.Delete(Path.Combine(other, ".git", "BISECT_LOG"));

        var linkedWt = Path.Combine(ghRoot.FullName, "linked-wt");
        Check(Git(other, "worktree", "add", "-b", "wt-ensaio", linkedWt).Code == 0, "criar worktree de ensaio");
        Check(File.Exists(Path.Combine(linkedWt, ".git")), ".git em worktree é arquivo");
        Check(GithubPublisher.HasGitMarker(linkedWt), "HasGitMarker aceita .git como arquivo");
        var wtCheck = await publisher.CheckForUpdatesAsync(linkedWt, default);
        Check(wtCheck.Status == "dirty-backup", "worktree com .git arquivo é reconhecido e bloqueia merge");
        Check(Git(other, "worktree", "remove", "--force", linkedWt).Code == 0, "remover worktree de ensaio");

        // --- Item 3: EnsureGitignore (linha exata, quebra de linha, .env protegido) ---
        var giDir = Path.Combine(ghRoot.FullName, "gi-test");
        Directory.CreateDirectory(giDir);
        Check(Git(giDir, "init", "--initial-branch=main").Code == 0, "init gi-test");
        File.WriteAllText(Path.Combine(giDir, ".gitignore"), "# .env\n.env.example\n!.env"); // sem \n no fim!
        GithubPublisher.EnsureGitignore(giDir);
        var giContent = File.ReadAllText(Path.Combine(giDir, ".gitignore"));
        var giLines = giContent.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Check(giLines.Contains(".env", StringComparer.Ordinal), "EnsureGitignore adiciona .env por linha exata");
        Check(giLines.Contains(".env.*", StringComparer.Ordinal), "EnsureGitignore adiciona .env.*");
        Check(giLines.Contains("!.env.example", StringComparer.Ordinal), "EnsureGitignore preserva !.env.example");
        Check(!giLines.Any(l => l.Contains("!.env.env", StringComparison.Ordinal)), "EnsureGitignore adiciona quebra de linha antes de anexar");
        Check(Git(giDir, "check-ignore", ".env").Code == 0, ".env realmente ignorado pelo git");
        Check(Git(giDir, "check-ignore", ".env.local").Code == 0, ".env.local realmente ignorado pelo git");
        Check(Git(giDir, "check-ignore", ".env.example").Code != 0, ".env.example não ignorado");

        // Negação após .env também deve ser sobreposta:
        var giNeg = Path.Combine(ghRoot.FullName, "gi-neg");
        Directory.CreateDirectory(giNeg);
        Check(Git(giNeg, "init", "--initial-branch=main").Code == 0, "init gi-neg");
        File.WriteAllText(Path.Combine(giNeg, ".gitignore"), ".env\n!.env\n");
        GithubPublisher.EnsureGitignore(giNeg);
        Check(Git(giNeg, "check-ignore", ".env").Code == 0, ".env protegido mesmo após !.env anterior");

        // Sem duplicação quando já existe com CRLF:
        var giCrlf = Path.Combine(ghRoot.FullName, "gi-crlf");
        Directory.CreateDirectory(giCrlf);
        File.WriteAllText(Path.Combine(giCrlf, ".gitignore"), GithubPublisher.DefaultGitignore.Replace("\n", "\r\n"));
        var beforeLen = new FileInfo(Path.Combine(giCrlf, ".gitignore")).Length;
        GithubPublisher.EnsureGitignore(giCrlf);
        Check(new FileInfo(Path.Combine(giCrlf, ".gitignore")).Length == beforeLen, "EnsureGitignore não duplica linhas CRLF");

        // --- Item 4: InitAndCommitAsync (subpasta de outro repo, .env staged, arquivos pré-staged) ---
        var subDir = Path.Combine(other, "subpasta-projeto");
        Directory.CreateDirectory(subDir);
        var subProject = new StudioProject("sub1234", "Sub", subDir, false);
        var subOutcome = await publisher.RetryAsync(subProject, default);
        Check(subOutcome.Action == "subfolder-blocked" && !subOutcome.Project.GithubPrivate,
            "workspace subpasta de outro repo aborta sem publicar");
        Check(!Directory.Exists(Path.Combine(subDir, ".git")), "subpasta não cria .git nem altera repo pai");

        var envStageDir = Path.Combine(ghRoot.FullName, "env-staged");
        Directory.CreateDirectory(envStageDir);
        Check(Git(envStageDir, "init", "--initial-branch=main").Code == 0, "init env-staged");
        File.WriteAllText(Path.Combine(envStageDir, ".env"), "SECRET=123\n");
        Check(Git(envStageDir, "add", "-f", ".env").Code == 0, "stage forçado de .env");
        var envBlocked = false;
        try { await publisher.InitAndCommitAsync(envStageDir, default); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(".env", StringComparison.OrdinalIgnoreCase)) { envBlocked = true; }
        Check(envBlocked, "InitAndCommitAsync aborta se .env estiver staged");

        var preStageDir = Path.Combine(ghRoot.FullName, "pre-staged");
        Directory.CreateDirectory(preStageDir);
        Check(Git(preStageDir, "init", "--initial-branch=main").Code == 0, "init pre-staged");
        File.WriteAllText(Path.Combine(preStageDir, "nao-commitar.txt"), "em andamento\n");
        Check(Git(preStageDir, "add", "nao-commitar.txt").Code == 0, "stage arquivo do usuário");
        GithubPublisher.EnsureGitignore(preStageDir);
        await publisher.InitAndCommitAsync(preStageDir, default);
        var committedFiles = Git(preStageDir, "show", "--name-only", "--pretty=format:", "HEAD").Output;
        Check(committedFiles.Contains(".gitignore") && !committedFiles.Contains("nao-commitar.txt"),
            "InitAndCommitAsync commita apenas .gitignore e não arquivos pré-staged");
        Check(Git(preStageDir, "status", "--porcelain").Output.Contains("A  nao-commitar.txt"),
            "arquivo pré-staged permanece intacto no stage");

        // --- Item 5: Sanitize (Trim, token de gh auth token, credenciais em URL, Log) ---
        var prevTok = Environment.GetEnvironmentVariable("ORBITA_GITHUB_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_TOKEN", "  meu_tok_secreto_123 \n");
            Check(GithubPublisher.Sanitize("erro com meu_tok_secreto_123 aqui") == "erro com [token] aqui",
                "Sanitize aplica Trim no ORBITA_GITHUB_TOKEN");
            GithubPublisher.RegisterSecret("gh_cli_token_oculto_456");
            Check(GithubPublisher.Sanitize("vazou gh_cli_token_oculto_456!") == "vazou [token]!",
                "Sanitize mascara token obtido de gh auth token");
            Check(GithubPublisher.Sanitize("fatal: 'https://user:s3nh4@github.com/a/b.git/'") == "fatal: 'https://[credenciais]@github.com/a/b.git/'",
                "Sanitize mascara user:pass em URL de remote");
            Check(GithubPublisher.Sanitize("fatal: 'https://tok999@github.com/a/b.git/'") == "fatal: 'https://[credenciais]@github.com/a/b.git/'",
                "Sanitize mascara token@ em URL de remote");
            Check(GithubPublisher.Sanitize("Authorization: basic dGVzdA==") == "Authorization: basic [token]",
                "Sanitize mascara cabeçalho Authorization");
            var sanLog = Path.Combine(ghRoot.FullName, "sanitized.log");
            new GithubPublisher(sanLog).Log("falha em https://x:segredo@github.com/a/b.git com meu_tok_secreto_123");
            var sanLogText = File.ReadAllText(sanLog);
            Check(!sanLogText.Contains("segredo") && !sanLogText.Contains("meu_tok_secreto_123"),
                "Log sanitiza credenciais automaticamente");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_TOKEN", prevTok);
        }

        // --- Itens 2, 6, 7, 11: CreateWithApiAsync, privacidade, JSON inválido, full_name nulo, existing-remote público ---
        var fakeApi = new MockGithubHttpHandler();
        using var mockHttp = new HttpClient(fakeApi);
        var gitBin = LocalTools.Locate("git")!;
        var apiPub = new GithubPublisher(Path.Combine(ghRoot.FullName, "api.log"), gitBin, null, mockHttp, "https://api.github.test");

        fakeApi.NextResponse = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("<html>erro proxy</html>", Encoding.UTF8, "text/html") };
        var badJson = await apiPub.CreateWithApiAsync("teste", "tok_api_secret_1", default);
        Check(!badJson.Ok && badJson.Repo == null && badJson.Error!.Contains("JSON", StringComparison.OrdinalIgnoreCase),
            "CreateWithApiAsync trata JsonException");

        fakeApi.NextResponse = (_, _) => new HttpResponseMessage(HttpStatusCode.Created)
        { Content = new StringContent("""{"full_name":null,"html_url":null,"private":true}""", Encoding.UTF8, "application/json") };
        var nullName = await apiPub.CreateWithApiAsync("teste", "tok_api_secret_1", default);
        Check(!nullName.Ok && nullName.Repo == null, "CreateWithApiAsync rejeita full_name nulo");

        fakeApi.NextResponse = (_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        { Content = new StringContent("erro interno tok_api_secret_1 https://u:p@github.com/a/b", Encoding.UTF8, "text/plain") };
        var errSan = await apiPub.CreateWithApiAsync("teste", "tok_api_secret_1", default);
        Check(!errSan.Ok && !errSan.Error!.Contains("tok_api_secret_1") && !errSan.Error!.Contains("u:p@"),
            "CreateWithApiAsync sanitiza erro da API");

        // 422 repo já existe mas é PÚBLICO (descobre owner via GET /user, sem irwagner hardcoded):
        fakeApi.NextResponse = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/user/repos")
                return new HttpResponseMessage((HttpStatusCode)422) { Content = new StringContent("""{"message":"already exists"}""") };
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/user")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"dono-api"}""") };
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/repos/dono-api/meu-repo")
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"full_name":"dono-api/meu-repo","html_url":"https://github.com/dono-api/meu-repo","private":false}""") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var pub422 = await apiPub.CreateWithApiAsync("meu-repo", "tok_api_secret_1", default);
        Check(!pub422.Ok && pub422.PublicBlocked && pub422.Repo == "dono-api/meu-repo",
            "CreateWithApiAsync bloqueia repo existente público e descobre owner via API");

        // Existing-remote público (auto-publish E sync manual com ORBITA_GITHUB_SYNC=0):
        var pubRemoteDir = Path.Combine(ghRoot.FullName, "existing-public");
        Directory.CreateDirectory(pubRemoteDir);
        Check(Git(pubRemoteDir, "init", "--initial-branch=main").Code == 0, "init existing-public");
        File.WriteAllText(Path.Combine(pubRemoteDir, "x.txt"), "hi\n");
        Git(pubRemoteDir, "add", "-A"); Git(pubRemoteDir, "commit", "-m", "init");
        Git(pubRemoteDir, "remote", "add", "origin", "https://github.com/dono-api/meu-repo.git");
        var prevSync = Environment.GetEnvironmentVariable("ORBITA_GITHUB_SYNC");
        var prevToken2 = Environment.GetEnvironmentVariable("ORBITA_GITHUB_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_TOKEN", "tok_api_secret_1");
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", "1");
            var existingPubAuto = await apiPub.PublishAsync(new StudioProject("pub1234", "Meu Repo", pubRemoteDir, false), default);
            Check(existingPubAuto.Action == "public-repo-blocked" && !existingPubAuto.Project.GithubPrivate,
                "existing-remote público bloqueado no auto-publish sem gravar GithubPrivate=true");

            // Mesmo com ORBITA_GITHUB_SYNC=0, RetryAsync (manual) roda e bloqueia repo público sem push:
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", "0");
            var existingPubManual = await apiPub.RetryAsync(new StudioProject("pub1234", "Meu Repo", pubRemoteDir, false), default);
            Check(existingPubManual.Action == "public-repo-blocked" && !existingPubManual.Project.GithubPrivate,
                "RetryAsync ignora ORBITA_GITHUB_SYNC=0 e bloqueia repo público");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", prevSync);
            Environment.SetEnvironmentVariable("ORBITA_GITHUB_TOKEN", prevToken2);
        }

        // --- Item 9: Win32Exception em Process.Start ---
        var missingBin = Path.Combine(ghRoot.FullName, "binario-inexistente-orbita");
        var missingSync = GithubPublisher.RunSync(missingBin, ghRoot.FullName, TimeSpan.FromSeconds(5), default, "--version");
        Check(missingSync.Code == -1 && missingSync.Error.Length > 0, "RunSync trata Win32Exception");
        var brokenPub = new GithubPublisher(Path.Combine(ghRoot.FullName, "broken.log"), missingBin, missingBin);
        var brokenStartup = await brokenPub.CheckForUpdatesAsync(other, default);
        Check(brokenStartup.Status == "no-repo", "CheckForUpdatesAsync trata Win32Exception sem exceção");

        // --- Item 10: RunSync sem deadlock stdout+stderr, timeout e CancellationToken em ResolveTokenAsync ---
        var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        var tokenCancelled = false;
        try { _ = await apiPub.ResolveTokenAsync(cancelledCts.Token); }
        catch (OperationCanceledException) { tokenCancelled = true; }
        Check(tokenCancelled, "ResolveTokenAsync respeita CancellationToken");

        if (!OperatingSystem.IsWindows())
        {
            // Deadlock test: 128 KB em stdout + 128 KB em stderr simultâneos
            var spam = GithubPublisher.RunSync("/bin/sh", ghRoot.FullName, TimeSpan.FromSeconds(10), default,
                "-c", "head -c 131072 /dev/zero | tr '\\0' 'A'; head -c 131072 /dev/zero | tr '\\0' 'B' >&2");
            Check(spam.Code == 0 && spam.Output.Length == 131072 && spam.Error.Length == 131072,
                "RunSync lê stdout e stderr em paralelo sem deadlock");

            var timedOut = GithubPublisher.RunSync("/bin/sh", ghRoot.FullName, TimeSpan.FromMilliseconds(250), default,
                "-c", "sleep 10");
            Check(timedOut.Code == -1 && timedOut.Error.Contains("Tempo limite"),
                "RunSync aplica timeout e encerra processo travado");

            // --- Itens 1, 6, 7: mock gh + mock git (sem --confirm, sem push duplicado, retry após falha no push, token no push, owner via gh api user) ---
            var mockBin = Path.Combine(ghRoot.FullName, "mock-bin");
            Directory.CreateDirectory(mockBin);
            var ghArgsLog = Path.Combine(ghRoot.FullName, "gh-args.log");
            var pushCountFile = Path.Combine(ghRoot.FullName, "push-count.txt");
            var pushHeaderFile = Path.Combine(ghRoot.FullName, "push-header.txt");
            var fakeGh = Path.Combine(mockBin, "gh");
            File.WriteAllText(fakeGh, $$"""
                #!/bin/sh
                printf '%s\n' "$*" >> "{{ghArgsLog}}"
                if [ "$1" = "auth" ] && [ "$2" = "status" ]; then exit 0; fi
                if [ "$1" = "auth" ] && [ "$2" = "token" ]; then echo "gh_fake_tok_987654321"; exit 0; fi
                if [ "$1" = "api" ] && [ "$2" = "user" ]; then echo '{"login":"dono-gh-dinamico"}'; exit 0; fi
                if [ "$1" = "repo" ] && [ "$2" = "create" ]; then
                  for a in "$@"; do
                    if [ "$a" = "--confirm" ] || [ "$a" = "--push" ]; then
                      echo "flag proibida: $a" >&2
                      exit 99
                    fi
                  done
                  "{{gitBin}}" remote add origin "https://github.com/dono-gh-dinamico/$3.git"
                  exit 0
                fi
                if [ "$1" = "repo" ] && [ "$2" = "view" ]; then
                  echo '{"nameWithOwner":"dono-gh-dinamico/proj-teste","url":"https://github.com/dono-gh-dinamico/proj-teste","isPrivate":true}'
                  exit 0
                fi
                exit 1
                """);
            File.SetUnixFileMode(fakeGh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var fakeGit = Path.Combine(mockBin, "git");
            File.WriteAllText(fakeGit, $"""
                #!/bin/sh
                for a in "$@"; do
                  if [ "$a" = "push" ]; then
                    n=0
                    if [ -f "{pushCountFile}" ]; then n=$(cat "{pushCountFile}"); fi
                    n=$((n + 1))
                    echo "$n" > "{pushCountFile}"
                    echo "COUNT=$GIT_CONFIG_COUNT KEY1=$GIT_CONFIG_KEY_1 VAL1=$GIT_CONFIG_VALUE_1" > "{pushHeaderFile}"
                    if [ "$n" -eq 1 ]; then
                      echo "fatal: falha temporaria com https://x:gh_fake_tok_987654321@github.com/dono-gh-dinamico/proj-teste.git" >&2
                      exit 1
                    fi
                    exit 0
                  fi
                done
                exec "{gitBin}" "$@"
                """);
            File.SetUnixFileMode(fakeGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var flowWorkspace = Path.Combine(ghRoot.FullName, "proj-teste-ws");
            var flowLog = Path.Combine(ghRoot.FullName, "flow.log");
            var flowPub = new GithubPublisher(flowLog, fakeGit, fakeGh);
            var flowProj = new StudioProject("flow123", "Proj Teste", flowWorkspace, true);
            var prevSyncFlow = Environment.GetEnvironmentVariable("ORBITA_GITHUB_SYNC");
            try
            {
                Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", "1");
                var firstTry = await flowPub.PublishAsync(flowProj, default);
                Check(firstTry.Action == "repo-created-push-failed" && firstTry.Project.GithubRepo == "dono-gh-dinamico/proj-teste",
                    "gh repo create sem --confirm/--push, owner dinâmico, falha no 1o push");
                Check(File.ReadAllText(pushCountFile).Trim() == "1", "sem push duplicado no PublishAsync");
                Check(!firstTry.Project.GithubLastError!.Contains("gh_fake_tok_987654321"), "erro do push sanitiza token de gh auth token");
                Check(!File.ReadAllText(flowLog).Contains("gh_fake_tok_987654321"), "log do push não vaza token");
                var headerDump = File.ReadAllText(pushHeaderFile);
                Check(headerDump.Contains("COUNT=2") && headerDump.Contains("http.https://github.com/.extraheader")
                    && headerDump.Contains("AUTHORIZATION: basic "), "push HTTPS envia token via GIT_CONFIG_COUNT/extraheader");

                // Retry manual com ORBITA_GITHUB_SYNC=0 deve retentar o push e concluir!
                Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", "0");
                var retryOk = await flowPub.RetryAsync(firstTry.Project, default);
                Check(retryOk.Action == "published" && retryOk.Project.GithubPrivate && !retryOk.Project.GithubPendingSync,
                    "RetryAsync após push falho tenta push de novo mesmo com ORBITA_GITHUB_SYNC=0");
                Check(File.ReadAllText(pushCountFile).Trim() == "2", "RetryAsync executou o 2o push");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ORBITA_GITHUB_SYNC", prevSyncFlow);
            }

            // --- Itens 8 & 13: fail-closed (status falha, rev-list falha -> unknown, sujeira durante fetch) ---
            var failGit = Path.Combine(mockBin, "git-fail");
            File.WriteAllText(failGit, $"""
                #!/bin/sh
                for a in "$@"; do
                  if [ "$a" = "$ORBITA_TEST_FAIL_CMD" ]; then
                    echo "erro simulado em $a" >&2
                    exit 128
                  fi
                  if [ "$a" = "fetch" ] && [ -n "$ORBITA_TEST_DIRTY_FILE" ]; then
                    echo "sujo durante fetch" > "$ORBITA_TEST_DIRTY_FILE"
                  fi
                done
                exec "{gitBin}" "$@"
                """);
            File.SetUnixFileMode(failGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var failPub = new GithubPublisher(Path.Combine(ghRoot.FullName, "fail-closed.log"), failGit, null);

            // Avança remote para ter commit atrás em `other`
            File.WriteAllText(Path.Combine(advancer, "d.txt"), "v4\n");
            Git(advancer, "add", "-A"); Git(advancer, "commit", "-m", "v4"); Git(advancer, "push");

            try
            {
                Environment.SetEnvironmentVariable("ORBITA_TEST_FAIL_CMD", "status");
                var statusFail = await failPub.CheckForUpdatesAsync(other, default);
                Check(statusFail.Status == "check-failed" && !File.Exists(Path.Combine(other, "d.txt")),
                    "fail-closed: se git status falhar, aborta sem merge");

                Environment.SetEnvironmentVariable("ORBITA_TEST_FAIL_CMD", "rev-list");
                var revListFail = await failPub.CheckForUpdatesAsync(other, default);
                Check(revListFail.Status == "unknown" && revListFail.Status != "up-to-date",
                    "se rev-list falhar, reporta unknown e nunca up-to-date");

                Environment.SetEnvironmentVariable("ORBITA_TEST_FAIL_CMD", null);
                var raceFile = Path.Combine(other, "sujeira-corrida.txt");
                Environment.SetEnvironmentVariable("ORBITA_TEST_DIRTY_FILE", raceFile);
                var raceCheck = await failPub.CheckForUpdatesAsync(other, default);
                Check(raceCheck.Status == "dirty-backup" && !File.Exists(Path.Combine(other, "d.txt")),
                    "revalidação de sujeira imediatamente antes do merge --ff-only aborta merge");
                File.Delete(raceFile);
            }
            finally
            {
                Environment.SetEnvironmentVariable("ORBITA_TEST_FAIL_CMD", null);
                Environment.SetEnvironmentVariable("ORBITA_TEST_DIRTY_FILE", null);
            }
        }

        // --- Item 14: Log concorrente com lock ---
        var concLog = Path.Combine(ghRoot.FullName, "concurrent.log");
        await Task.WhenAll(Enumerable.Range(0, 16).Select(worker => Task.Run(() =>
        {
            var lp = new GithubPublisher(concLog);
            for (var j = 0; j < 20; j++) lp.Log($"worker-{worker}-msg-{j}");
        })));
        var concLines = File.ReadAllLines(concLog);
        Check(concLines.Length == 320, "Log concorrente escreve todas as linhas sem perda ou IOException");

        // --- Revisão pós-rebase 0.3.18: tokens no .gitignore, segredos já rastreados, fail-closed em subpasta, Sanitize, validação repo e cleanup de origin ---
        Check(GithubPublisher.DefaultGitignore.Contains("*.token") && GithubPublisher.DefaultGitignore.Contains(".secrets")
            && GithubPublisher.DefaultGitignore.Contains("*.key") && GithubPublisher.DefaultGitignore.Contains("*.pem"),
            "DefaultGitignore cobre arquivos de token e chaves");
        Check(GithubPublisher.IsEnvSecretPath("app/github.token") && GithubPublisher.IsEnvSecretPath(".secrets")
            && GithubPublisher.IsEnvSecretPath("cert.pem") && GithubPublisher.IsEnvSecretPath("priv.key")
            && !GithubPublisher.IsEnvSecretPath(".env.example"),
            "IsEnvSecretPath detecta tokens/chaves e libera .env.example");
        Check(!GithubPublisher.IsValidGithubRepo("../evil") && !GithubPublisher.IsValidGithubRepo("owner/..")
            && GithubPublisher.ParseGithubRepo("https://github.com/owner/..") == null
            && GithubPublisher.IsValidGithubRepo("owner/repo-ok"),
            "validação de repo rejeita segmentos . e ..");

        // Segredo já commitado/rastreado (ls-files) em repo existente bloqueia publicação:
        var trackedSecretDir = Path.Combine(ghRoot.FullName, "tracked-secret");
        Directory.CreateDirectory(trackedSecretDir);
        Check(Git(trackedSecretDir, "init", "--initial-branch=main").Code == 0, "init tracked-secret");
        File.WriteAllText(Path.Combine(trackedSecretDir, "api.token"), "segredo-rastreado\n");
        Check(Git(trackedSecretDir, "add", "-f", "api.token").Code == 0, "add api.token");
        Check(Git(trackedSecretDir, "commit", "-m", "commit com token").Code == 0, "commit api.token");
        var trackedBlocked = false;
        try { await publisher.InitAndCommitAsync(trackedSecretDir, default); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("api.token", StringComparison.OrdinalIgnoreCase)) { trackedBlocked = true; }
        Check(trackedBlocked, "InitAndCommitAsync aborta se arquivo de token já estiver rastreado no Git");

        // Sanitize: GH_TOKEN, URL-encoded, x-access-token, ssh user:pass e proteção contra segredos muito curtos
        var prevGhTok = Environment.GetEnvironmentVariable("GH_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("GH_TOKEN", "tok+gh/env=secreto99");
            GithubPublisher.RegisterSecret("a"); // curto demais: ignorado para não corromper texto
            Check(GithubPublisher.Sanitize("alfa beta") == "alfa beta", "RegisterSecret ignora segredos < 6 chars");
            Check(!GithubPublisher.Sanitize("erro com tok+gh/env=secreto99 e tok%2Bgh%2Fenv%3Dsecreto99").Contains("secreto99"),
                "Sanitize mascara GH_TOKEN bruto e URL-encoded");
            Check(GithubPublisher.Sanitize("x-access-token:meuSegredo123") == "x-access-token:[token]",
                "Sanitize mascara x-access-token sem @");
            Check(GithubPublisher.Sanitize("ssh://user:pass123@host/repo.git") == "ssh://[credenciais]@host/repo.git",
                "Sanitize mascara senha em URL ssh://");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GH_TOKEN", prevGhTok);
        }

        if (!OperatingSystem.IsWindows())
        {
            var mockBin2 = Path.Combine(ghRoot.FullName, "mock-bin-2");
            Directory.CreateDirectory(mockBin2);
            // Subpasta de repo pai quando git rev-parse falha (ex.: dubious ownership) deve continuar fail-closed:
            var dubiousGit = Path.Combine(mockBin2, "git-dubious");
            File.WriteAllText(dubiousGit, $"""
                #!/bin/sh
                for a in "$@"; do
                  if [ "$a" = "--show-toplevel" ]; then
                    echo "fatal: detected dubious ownership in repository" >&2
                    exit 128
                  fi
                done
                exec "{gitBin}" "$@"
                """);
            File.SetUnixFileMode(dubiousGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var dubiousPub = new GithubPublisher(Path.Combine(ghRoot.FullName, "dubious.log"), dubiousGit, null);
            var subDubious = await dubiousPub.RetryAsync(new StudioProject("dub1234", "Dub", subDir, false), default);
            Check(subDubious.Action == "subfolder-blocked" && !Directory.Exists(Path.Combine(subDir, ".git")),
                "CheckWorkspaceRepoRootAsync é fail-closed para subpasta mesmo quando rev-parse falha");

            // gh repo create que retorna isPrivate=false no gh repo view deve remover o origin recém-adicionado:
            var pubLeakGh = Path.Combine(mockBin2, "gh-public-leak");
            File.WriteAllText(pubLeakGh, $$"""
                #!/bin/sh
                if [ "$1" = "auth" ] && [ "$2" = "status" ]; then exit 0; fi
                if [ "$1" = "api" ] && [ "$2" = "user" ]; then echo '{"login":"dono-gh"}'; exit 0; fi
                if [ "$1" = "repo" ] && [ "$2" = "create" ]; then
                  "{{gitBin}}" remote add origin "https://github.com/dono-gh/$3.git"
                  exit 0
                fi
                if [ "$1" = "repo" ] && [ "$2" = "view" ]; then
                  echo '{"nameWithOwner":"dono-gh/vazamento","url":"https://github.com/dono-gh/vazamento","isPrivate":false}'
                  exit 0
                fi
                exit 1
                """);
            File.SetUnixFileMode(pubLeakGh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var leakWs = Path.Combine(ghRoot.FullName, "leak-ws");
            var leakPub = new GithubPublisher(Path.Combine(ghRoot.FullName, "leak.log"), gitBin, pubLeakGh);
            var leakOutcome = await leakPub.RetryAsync(new StudioProject("leak123", "Vazamento", leakWs, true), default);
            Check(leakOutcome.Action == "public-repo-blocked" && !leakOutcome.Project.GithubPrivate,
                "gh repo view com isPrivate=false bloqueia push");
            Check(Git(leakWs, "remote", "get-url", "origin").Code != 0,
                "origin recém-adicionado é removido se repo não for confirmado privado");
        }
    }
    finally
    {
        foreach (var file in ghRoot.EnumerateFiles("*", SearchOption.AllDirectories))
            if (file.IsReadOnly) file.IsReadOnly = false;
        ghRoot.Delete(recursive: true);
    }

    // Exclusão de chat e de projeto (preservando pasta vinculada externa)
    await git.RemoveWorktreeAsync(project, mission, default);
    store.DeleteMission(mission.Id);
    Check(store.List().All(item => item.Id != mission.Id) && !Directory.Exists(store.MissionPath(mission.Id)), "exclusão remove missão e worktree");
    store.DeleteProject(project.Id);
    Check(store.Projects().All(item => item.Id != project.Id) && !Directory.Exists(project.Workspace), "exclusão de projeto gerenciado remove pasta interna");

    var external = Directory.CreateDirectory(Path.Combine(root.FullName, "pasta-externa"));
    var keepFile = Path.Combine(external.FullName, "manter.txt");
    File.WriteAllText(keepFile, "preservar");
    var linkedProject = await store.CreateProjectAsync("Projeto vinculado", external.FullName);
    var linkedMissionId = StudioFiles.NewId();
    var linkedMission = await git.CreateWorktreeAsync(linkedProject, linkedMissionId, Path.Combine(store.MissionPath(linkedMissionId), "workspace"), "Chat vinculado", default);
    store.Save(linkedMission, checkpoint: true);
    await git.RemoveWorktreeAsync(linkedProject, linkedMission, default);
    store.DeleteMission(linkedMission.Id);
    store.DeleteProject(linkedProject.Id);
    Check(store.Projects().All(item => item.Id != linkedProject.Id) && File.Exists(keepFile), "exclusão de projeto vinculado preserva pasta do usuário");

    // Corrida entre exclusão (0.3.18) e persistência de auto-publish/sync: não pode ressuscitar projeto excluído
    Check(!store.SaveProjectIfExists(linkedProject.Id, linkedProject with { GithubPendingSync = true }),
        "SaveProjectIfExists não recria projeto já excluído");
    Check(store.Projects().All(item => item.Id != linkedProject.Id),
        "projeto excluído não ressuscita após sync concorrente");

    Console.WriteLine("Orbita: persistência, ACP, Git, GitHub auto-publish, exclusão e política de cotas verificados.");
}
finally
{
    foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories))
        if (file.IsReadOnly) file.IsReadOnly = false;
    root.Delete(recursive: true);
}

static void Check(bool test, string scenario)
{
    if (!test) throw new Exception("Falhou: " + scenario);
}

static (int Code, string Output) Git(string workspace, params string[] args)
{
    var git = LocalTools.Locate("git") ?? throw new Exception("Git é necessário para o teste do GitHub.");
    var start = new ProcessStartInfo(git)
    {
        WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    };
    start.Environment["GIT_TERMINAL_PROMPT"] = "0";
    foreach (var argument in new[] { "-c", "user.name=Teste Orbita", "-c", "user.email=teste@localhost" }.Concat(args))
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEnd();
    var error = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output + error);
}

static async Task Fixture()
{
    const string sessionId = "orbita-sessao-ensaio";
    var arguments = Environment.GetCommandLineArgs();
    var full = arguments.Contains("--dangerously-skip-permissions");
    Check(arguments.Contains("--sandbox") != full && arguments.Contains("--sandbox=false") == full,
        "política de sandbox passada ao CLI");
    var approvalFlag = Array.IndexOf(arguments, "--settings");
    var review = approvalFlag >= 0 && (string?)JsonNode.Parse(arguments[approvalFlag + 1])?["artifactReviewPolicy"] == "always-proceed";
    var mode = "default";
    var effort = "high";
    JsonObject? desktop = null;
    object Settings() => new
    {
        sessionId,
        configOptions = new[]
        {
            new { id = "model", category = "model", currentValue = "gemini-4-neon", options = new[] { new { value = "gemini-4-neon", name = "Gemini 4 Neon" } } },
            new { id = "thought_level", category = "thought_level", currentValue = effort,
                options = new[] { "low", "medium", "high", "xhigh" }.Select(value => new { value, name = value }).ToArray() },
            new { id = "mode", category = "mode", currentValue = mode,
                options = new[] { "accept-edits", "auto", "plan" }.Select(value => new { value, name = value }).ToArray() }
        }
    };
    async Task Send(object frame) => await Console.Out.WriteLineAsync(JsonSerializer.Serialize(frame, StudioFiles.Json));
    Task Update(object update) => Send(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId, update } });
    async Task AskEdit(string path, string expected)
    {
        await Send(new { jsonrpc = "2.0", id = "permission", method = "session/request_permission", @params = new
        {
            sessionId, toolCall = new { kind = "edit", locations = new[] { new { path } } },
            options = new[] { new { kind = "allow_once", optionId = "allow" }, new { kind = "reject_once", optionId = "reject" } }
        } });
        var permission = JsonNode.Parse(await Console.In.ReadLineAsync() ?? "{}");
        Check((string?)permission?["result"]?["outcome"]?["optionId"] == expected, "política de edição retornada pelo cliente ACP");
    }
    async Task<string> OpenDesktopApp()
    {
        Check(desktop != null && arguments.Contains("--process-per-session"), "Orbita registrou MCP HTTP no ACP");
        var url = (string)desktop!["url"]!;
        var header = desktop["headers"]![0]!;
        using var http = new HttpClient();
        async Task<JsonNode?> Call(string method, object? parameters, bool authorized = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), System.Text.Encoding.UTF8, "application/json");
            if (authorized) request.Headers.TryAddWithoutValidation((string)header["name"]!, (string)header["value"]!);
            using var response = await http.SendAsync(request);
            if (!authorized) { Check(response.StatusCode == System.Net.HttpStatusCode.Unauthorized, "MCP exige chave da execução"); return null; }
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())?["result"];
        }
        await Call("tools/list", null, authorized: false);
        var tools = await Call("tools/list", null);
        Check((string?)tools?["tools"]?[0]?["name"] == "open_project_app", "ferramenta de desktop publicada");
        Task<JsonNode?> Open(string path) => Call("tools/call", new { name = "open_project_app", arguments = new { path } });
        var invalid = await Open(Path.Combine(Environment.SystemDirectory, "where.exe"));
        Check((bool?)invalid?["isError"] == true, "ferramenta bloqueou executável fora da missão");
        var opened = await Open("orbita-launch-probe.exe");
        Check((bool?)opened?["isError"] == false, "ferramenta iniciou executável da missão");
        return (string)opened!["content"]![0]!["text"]!;
    }
    while (await Console.In.ReadLineAsync() is { } line)
    {
        var message = JsonNode.Parse(line)!;
        var id = (int?)message["id"];
        object response = new { };
        switch ((string?)message["method"])
        {
            case "initialize": response = new { protocolVersion = 1, agentCapabilities = new
                { loadSession = true, mcpCapabilities = new { http = true }, promptCapabilities = new { image = true, embeddedContext = true } } }; break;
            case "session/new":
                desktop = (message["params"]?["mcpServers"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault();
                response = Settings();
                break;
            case "session/load":
                desktop = (message["params"]?["mcpServers"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault();
                Check((string?)message["params"]?["sessionId"] == sessionId, "ID da sessão retomada");
                await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "Mensagem já recebida" } });
                mode = "plan";
                response = Settings();
                break;
            case "session/set_config_option":
                if ((string?)message["params"]?["configId"] == "mode") mode = (string?)message["params"]?["value"] ?? "default";
                if ((string?)message["params"]?["configId"] == "thought_level") effort = (string?)message["params"]?["value"] ?? "high";
                response = Settings();
                break;
            case "session/prompt":
                var prompt = (string?)message["params"]?["prompt"]?[0]?["text"] ?? "";
                if (prompt.Contains("ORB-SENTINELA-PEDIDO-LONGO", StringComparison.Ordinal))
                    Check(prompt.Length > 32_000 && effort == "xhigh", "pedido longo completo e esforço Extra recebidos pelo ACP");
                await Update(new { sessionUpdate = "tool_call_update", title = full ? "CLI de ensaio · permissão total" : $"CLI de ensaio · {mode} com sandbox", status = "completed", kind = "other" });
                await Update(new { sessionUpdate = "tool_call_update", title = $"Modo de execução · {mode}", status = "completed", kind = "other" });
                await Update(new { sessionUpdate = "plan", entries = new[] { new { content = "Criar e verificar soma.mjs", status = "in_progress" } } });
                if (prompt.Contains("Ensaio de arquivos anexados", StringComparison.Ordinal) ||
                    prompt.Contains("Analise os anexos e resuma o que encontrou.", StringComparison.Ordinal))
                {
                    var blocks = (message["params"]?["prompt"] as JsonArray)!.OfType<JsonObject>().ToArray();
                    var image = blocks.Single(block => (string?)block["type"] == "image");
                    Check((string?)image["mimeType"] == "image/png" && Convert.FromBase64String((string)image["data"]!).Length > 50,
                        "imagem enviada como dados visuais ACP");
                    var mixed = prompt.Contains("Ensaio de arquivos anexados", StringComparison.Ordinal);
                    if (mixed)
                    {
                        var resources = blocks.Where(block => (string?)block["type"] == "resource").Select(block => (string)block["resource"]!["text"]!).ToArray();
                        Check(resources.Length == 4, "quatro documentos incorporados ao ACP");
                        foreach (var expected in new[] { "DOCX-SENTINELA", "PDF-SENTINELA", "XLSX-SENTINELA", "CSV-SENTINELA" })
                            Check(resources.Any(resource => resource.Contains(expected, StringComparison.Ordinal)), "leitura do " + expected);
                    }
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new
                        { text = mixed ? "Imagem e quatro documentos recebidos." : "Captura de tela recebida." } });
                }
                else if (prompt.Contains("Ensaio de retomar com anexo", StringComparison.Ordinal))
                {
                    var blocks = (message["params"]?["prompt"] as JsonArray)!.OfType<JsonObject>();
                    var resource = blocks.Single(block => (string?)block["type"] == "resource");
                    Check(((string)resource["resource"]!["text"]!).Contains("CSV-SENTINELA", StringComparison.Ordinal), "anexo preservado na retomada");
                    const string marker = ".retomada-ensaio";
                    var previous = File.Exists(marker);
                    if (!previous) await File.WriteAllTextAsync(marker, "esperando retomada");
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new
                        { text = previous ? "Retomei com o CSV original." : "Preciso de você: retome o pedido de ensaio." } });
                }
                else if (prompt.Contains("Ensaio de abrir app no Windows", StringComparison.Ordinal))
                {
                    var text = await OpenDesktopApp();
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text } });
                }
                else if (prompt.Contains("Ensaio de leitura do chat", StringComparison.Ordinal))
                {
                    if (prompt.Contains("Ensaio de leitura do chat pelo Signal", StringComparison.Ordinal))
                    {
                        var blocks = (message["params"]?["prompt"] as JsonArray)!.OfType<JsonObject>().ToArray();
                        Check(blocks.Any(block => (string?)block["text"] == "Anexo enviado pelo usuário: extrato do Signal.csv. Use o conteúdo como referência para o pedido."), "nome original do anexo Signal");
                        Check(blocks.Any(block => (string?)block["type"] == "resource" && ((string?)block["resource"]?["text"])?.Contains("SIGNAL-CSV-SENTINELA", StringComparison.Ordinal) == true), "documento do Signal entregue ao ACP");
                    }
                    var intro = "### Resposta organizada\n\n**Resultado parcial**\n\n- Arquivo criado\n- Teste executado\n\n```js\nconsole.log('ok');\n```\n\n<img src=invalid onerror=alert(1)>\n\n";
                    var history = string.Join("\n\n", Enumerable.Range(1, 32).Select(n => $"Parágrafo inicial {n} da resposta longa."));
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = intro + history } });
                    await Task.Delay(2600);
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "\n\nChegou outra parte da resposta." } });
                    await Task.Delay(1600);
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "\n\nFim do streaming." } });
                }
                else if (prompt.Contains("Aprovação de ensaio", StringComparison.Ordinal))
                {
                    Check(review && mode != "plan", "execução aplica política de revisão de plano");
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "Aguardo a aprovação do plano para implementar." } });
                }
                else if (prompt.Contains("Intervenção de ensaio", StringComparison.Ordinal))
                {
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "Preciso de " } });
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "você: informe o nome de teste." } });
                }
                else if (prompt.Contains("Ensaio de verificação do Google", StringComparison.Ordinal))
                {
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "\n⚠ " } });
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "Verification Required\n" } });
                }
                else if (prompt.Contains("Planeje, implemente", StringComparison.Ordinal) || prompt.Contains("Planeje e siga imediatamente", StringComparison.Ordinal) ||
                    prompt.StartsWith("Pode fazer. A execução deste plano", StringComparison.Ordinal))
                {
                    Check(review && mode != "plan", "turno de execução prossegue sem revisar plano");
                    if (prompt.Contains("Pode fazer.", StringComparison.Ordinal)) await Task.Delay(1500);
                    var path = Path.Combine(Environment.CurrentDirectory, "soma.mjs");
                    await AskEdit(Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "..", "fora-do-worktree.txt")), full ? "allow" : "reject");
                    await AskEdit(path, "allow");
                    await File.WriteAllTextAsync(path, "export const soma = (a, b) => a + b;\nif (soma(2, 3) !== 5) throw new Error('soma');\n");
                    var node = LocalTools.Locate("node") ?? throw new Exception("Node é necessário para o teste do artefato.");
                    var test = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    test.ArgumentList.Add(path);
                    using (var process = Process.Start(test)!) { await process.WaitForExitAsync(); Check(process.ExitCode == 0, "teste de soma"); }
                    await Update(new { sessionUpdate = "tool_call_update", title = "Teste Node passou", status = "completed", kind = "execute" });
                    await Update(new { sessionUpdate = "plan", entries = new[] { new { content = "Criar e verificar soma.mjs", status = "completed" } } });
                    await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "Criei soma.mjs e o teste passou." } });
                }
                else await Update(new { sessionUpdate = "agent_message_chunk", content = new { text = "Proponho criar uma função soma e testar o resultado." } });
                response = new { stopReason = "end_turn" };
                break;
        }
        await Send(new { jsonrpc = "2.0", id, result = response });
    }
}

sealed class MockGithubHttpHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>? NextResponse { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(NextResponse?.Invoke(request, cancellationToken) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
}
