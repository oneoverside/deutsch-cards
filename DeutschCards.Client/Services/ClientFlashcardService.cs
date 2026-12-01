using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.JSInterop;
using DeutschCards.Client.Models;

namespace DeutschCards.Client.Services;

// Браузерная версия FlashcardService для GitHub Pages:
// - стартовые данные грузятся из wwwroot/data/*.json (статика)
// - все изменения сохраняются в localStorage (между сессиями на этом устройстве)
// - опциональная синхронизация между устройствами через закрытый GitHub Gist (бесплатно, без сервера)
public class ClientFlashcardService
{
    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private readonly Lock _lock = new();
    private FlashcardDataStore _store = new();
    private List<LidQuestion> _lidQuestions = new();
    private bool _initialized;

    private const string StoreKey = "deutschcards_store_v1";
    private const string LidKey = "deutschcards_lid_v1";
    private const string SettingsKey = "deutschcards_gist_settings_v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public string SyncStatus { get; private set; } = string.Empty;
    public string? GistId { get; private set; }
    public bool HasToken { get; private set; }

    private string? _token;

    public ClientFlashcardService(HttpClient http, IJSRuntime js)
    {
        _http = http;
        _js = js;
    }

    public async Task InitAsync()
    {
        if (_initialized) return;

        // 1. Стартовые данные из статики
        try
        {
            var seedStore = await _http.GetFromJsonAsync<FlashcardDataStore>("data/flashcards.json", JsonOptions);
            if (seedStore != null && (seedStore.Lists.Count > 0 || seedStore.Cards.Count > 0))
                _store = seedStore;
        }
        catch { /* fallback к SeedDefaultData ниже */ }

        try
        {
            var lid = await _http.GetFromJsonAsync<List<LidQuestion>>("data/lid_questions.json", JsonOptions);
            if (lid != null && lid.Count > 0)
                _lidQuestions = lid
                    .Where(q => !q.Num.Contains('-') || q.Num.StartsWith("HE-", StringComparison.OrdinalIgnoreCase))
                    .ToList();
        }
        catch { }

        if (_store.Lists.Count == 0 && _store.Cards.Count == 0)
            SeedDefaultData();

        // 2. Поверх — пользовательские данные из localStorage этого браузера
        try
        {
            var localStore = await _js.InvokeAsync<string?>("localStorage.getItem", StoreKey);
            if (!string.IsNullOrWhiteSpace(localStore))
            {
                var parsed = JsonSerializer.Deserialize<FlashcardDataStore>(localStore, JsonOptions);
                if (parsed != null && (parsed.Lists.Count > 0 || parsed.Cards.Count > 0))
                    _store = parsed;
            }

            var localLid = await _js.InvokeAsync<string?>("localStorage.getItem", LidKey);
            if (!string.IsNullOrWhiteSpace(localLid))
            {
                var parsedLid = JsonSerializer.Deserialize<List<LidQuestion>>(localLid, JsonOptions);
                if (parsedLid != null && parsedLid.Count > 0)
                    _lidQuestions = parsedLid;
            }

            var settings = await _js.InvokeAsync<string?>("localStorage.getItem", SettingsKey);
            if (!string.IsNullOrWhiteSpace(settings))
            {
                var parsed = JsonSerializer.Deserialize<GistSettings>(settings, JsonOptions);
                if (parsed != null)
                {
                    GistId = string.IsNullOrWhiteSpace(parsed.GistId) ? null : parsed.GistId.Trim();
                    _token = string.IsNullOrWhiteSpace(parsed.Token) ? null : parsed.Token.Trim();
                    HasToken = !string.IsNullOrWhiteSpace(_token);
                }
            }
        }
        catch { }

        _initialized = true;
    }

    private void SeedDefaultData()
    {
        var listA1 = new FlashcardList { Name = "A1", Description = "Базовый уровень немецкого" };
        var listA2 = new FlashcardList { Name = "A2", Description = "Элементарный уровень" };
        var listIt = new FlashcardList { Name = "Комп. терминология", Description = "IT и компьютерные термины" };
        _store.Lists = [listA1, listA2, listIt];
        _store.Cards =
        [
            new Flashcard { Front = "der Computer", Back = "компьютер", ListIds = [listA1.Id, listIt.Id] },
            new Flashcard { Front = "die Tastatur", Back = "клавиатура", ListIds = [listA2.Id, listIt.Id] },
            new Flashcard { Front = "das Passwort", Back = "пароль", ListIds = [listA1.Id, listIt.Id] },
            new Flashcard { Front = "speichern", Back = "сохранять", ListIds = [listA2.Id, listIt.Id] },
            new Flashcard { Front = "herunterladen", Back = "скачивать (загружать)", ListIds = [listA2.Id, listIt.Id] },
            new Flashcard { Front = "Guten Morgen", Back = "Доброе утро", ListIds = [listA1.Id] },
            new Flashcard { Front = "sprechen", Back = "говорить, разговаривать", ListIds = [listA1.Id] },
            new Flashcard { Front = "verstehen", Back = "понимать", ListIds = [listA1.Id] },
            new Flashcard { Front = "die Erfahrung", Back = "опыт", ListIds = [listA2.Id] },
            new Flashcard { Front = "entwickeln", Back = "разрабатывать, развивать", ListIds = [listA2.Id, listIt.Id] },
            new Flashcard { Front = "das Netzwerk", Back = "сеть", ListIds = [listIt.Id] }
        ];
        if (_lidQuestions.Count > 0)
            ImportLidAsFlashcardsInternal();
    }

    // ---------- persistence (localStorage + optional Gist auto-push) ----------

    private async Task PersistAsync()
    {
        FlashcardDataStore snapshotStore;
        List<LidQuestion> snapshotLid;
        lock (_lock)
        {
            snapshotStore = new FlashcardDataStore
            {
                Lists = _store.Lists.Select(l => new FlashcardList { Id = l.Id, Name = l.Name, Description = l.Description }).ToList(),
                Cards = _store.Cards.Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList()
            };
            snapshotLid = _lidQuestions.Select(CloneLidQuestion).ToList();
        }

        try
        {
            await _js.InvokeVoidAsync("localStorage.setItem", StoreKey, JsonSerializer.Serialize(snapshotStore, JsonOptions));
            await _js.InvokeVoidAsync("localStorage.setItem", LidKey, JsonSerializer.Serialize(snapshotLid, JsonOptions));
        }
        catch { }

        // Тихий автопуш в Gist, если настроено (не блокируем UI при ошибке сети)
        if (!string.IsNullOrWhiteSpace(_token) && !string.IsNullOrWhiteSpace(GistId))
        {
            try { await PushToGistAsync(silent: true); }
            catch { }
        }
    }

    private void PersistFireAndForget()
    {
        _ = PersistAsync();
    }

    // ---------- Gist cloud sync ----------

    public async Task SaveGistSettingsAsync(string gistId, string token)
    {
        GistId = string.IsNullOrWhiteSpace(gistId) ? null : gistId.Trim();
        // Пустое поле токена = оставить ранее сохранённый токен
        if (!string.IsNullOrWhiteSpace(token))
            _token = token.Trim();
        else if (string.IsNullOrWhiteSpace(_token))
            _token = null;
        HasToken = !string.IsNullOrWhiteSpace(_token);
        try
        {
            await _js.InvokeVoidAsync("localStorage.setItem", SettingsKey,
                JsonSerializer.Serialize(new GistSettings { GistId = GistId ?? string.Empty, Token = _token ?? string.Empty }, JsonOptions));
        }
        catch { }
    }

    public async Task<string> PushToGistAsync(bool silent = false)
    {
        if (string.IsNullOrWhiteSpace(GistId) || string.IsNullOrWhiteSpace(_token))
        {
            if (!silent) SyncStatus = "Укажите Gist ID и Token для синхронизации.";
            return SyncStatus;
        }

        FlashcardDataStore snapshotStore;
        List<LidQuestion> snapshotLid;
        lock (_lock)
        {
            snapshotStore = _store;
            snapshotLid = _lidQuestions;
        }

        var payload = new
        {
            files = new Dictionary<string, object>
            {
                ["flashcards.json"] = new { content = JsonSerializer.Serialize(snapshotStore, JsonOptions) },
                ["lid_questions.json"] = new { content = JsonSerializer.Serialize(snapshotLid, JsonOptions) }
            }
        };

        using var req = new HttpRequestMessage(new HttpMethod("PATCH"), $"https://api.github.com/gists/{GistId.Trim()}");
        req.Headers.Add("Authorization", $"Bearer {_token!.Trim()}");
        req.Headers.Add("Accept", "application/vnd.github+json");
        req.Headers.Add("User-Agent", "DeutschCards-Client");
        req.Content = JsonContent.Create(payload);

        var resp = await _http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            SyncStatus = $"Ошибка отправки в Gist ({(int)resp.StatusCode}): {body[..Math.Min(200, body.Length)]}";
            return SyncStatus;
        }

        SyncStatus = $"Облако обновлено ✓ ({DateTime.Now:HH:mm:ss})";
        return SyncStatus;
    }

    public async Task<string> PullFromGistAsync()
    {
        if (string.IsNullOrWhiteSpace(GistId))
        {
            SyncStatus = "Укажите Gist ID для загрузки.";
            return SyncStatus;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/gists/{GistId.Trim()}");
        req.Headers.Add("Accept", "application/vnd.github+json");
        req.Headers.Add("User-Agent", "DeutschCards-Client");
        if (!string.IsNullOrWhiteSpace(_token))
            req.Headers.Add("Authorization", $"Bearer {_token!.Trim()}");

        var resp = await _http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            SyncStatus = $"Не удалось загрузить Gist ({(int)resp.StatusCode}). Проверьте ID и доступ.";
            return SyncStatus;
        }

        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var files = doc.RootElement.GetProperty("files");

            if (files.TryGetProperty("flashcards.json", out var f1)
                && f1.TryGetProperty("content", out var c1))
            {
                var parsed = JsonSerializer.Deserialize<FlashcardDataStore>(c1.GetString() ?? "{}", JsonOptions);
                if (parsed != null) lock (_lock) { _store = parsed; };
            }

            if (files.TryGetProperty("lid_questions.json", out var f2)
                && f2.TryGetProperty("content", out var c2))
            {
                var parsed = JsonSerializer.Deserialize<List<LidQuestion>>(c2.GetString() ?? "[]", JsonOptions);
                if (parsed != null && parsed.Count > 0) lock (_lock) { _lidQuestions = parsed; };
            }

            await PersistAsync();
            SyncStatus = $"Загружено из облака ✓ ({DateTime.Now:HH:mm:ss})";
        }
        catch (Exception ex)
        {
            SyncStatus = $"Ошибка разбора Gist: {ex.Message}";
        }

        return SyncStatus;
    }

    public async Task<string> ExportLocalJsonAsync()
    {
        // Скачивание бэкапа — вызывается из UI через JS
        return await PullFromGistAsync();
    }

    // ---------- тот же API, что и серверный FlashcardService (синхронный, in-memory) ----------

    public List<LidQuestion> GetAllLidQuestions()
    {
        lock (_lock) { return _lidQuestions.Select(CloneLidQuestion).ToList(); }
    }

    public List<LidQuestion> GetRandomLidQuestions(int count, bool includeHidden = false)
    {
        lock (_lock)
        {
            var pool = includeHidden ? _lidQuestions : _lidQuestions.Where(q => !q.IsHidden).ToList();
            if (pool.Count == 0) return new();
            return pool.OrderBy(_ => Random.Shared.Next())
                .Take(Math.Clamp(count, 1, pool.Count))
                .Select(CloneLidQuestion).ToList();
        }
    }

    public void SetLidQuestionHidden(string num, bool isHidden)
    {
        lock (_lock)
        {
            var q = _lidQuestions.FirstOrDefault(x => x.Num.Equals(num, StringComparison.OrdinalIgnoreCase));
            if (q == null) return;
            q.IsHidden = isHidden;
        }
        PersistFireAndForget();
    }

    public void SetAllLidQuestionsHidden(bool isHidden)
    {
        lock (_lock) { foreach (var q in _lidQuestions) q.IsHidden = isHidden; }
        PersistFireAndForget();
    }

    public void UpdateLidQuestion(LidQuestion updated)
    {
        lock (_lock)
        {
            var q = _lidQuestions.FirstOrDefault(x => x.Num.Equals(updated.Num, StringComparison.OrdinalIgnoreCase));
            if (q == null) return;
            q.Question = updated.Question.Trim();
            q.A = updated.A.Trim();
            q.B = updated.B.Trim();
            q.C = updated.C.Trim();
            q.D = updated.D.Trim();
            q.Solution = updated.Solution.Trim().ToLowerInvariant();
            q.Category = updated.Category.Trim();
            q.Context = updated.Context.Trim();
            q.IsHidden = updated.IsHidden;
            if (updated.Ru != null)
            {
                q.Ru ??= new LidTranslation();
                q.Ru.Question = updated.Ru.Question.Trim();
                q.Ru.A = updated.Ru.A.Trim();
                q.Ru.B = updated.Ru.B.Trim();
                q.Ru.C = updated.Ru.C.Trim();
                q.Ru.D = updated.Ru.D.Trim();
                q.Ru.Context = updated.Ru.Context.Trim();
            }
        }
        PersistFireAndForget();
    }

    private static LidQuestion CloneLidQuestion(LidQuestion q) => new()
    {
        Num = q.Num,
        Question = q.Question,
        A = q.A, B = q.B, C = q.C, D = q.D,
        Solution = q.Solution,
        Category = q.Category,
        Image = q.Image,
        Context = q.Context,
        IsHidden = q.IsHidden,
        Ru = q.Ru == null ? new LidTranslation() : new LidTranslation
        {
            Question = q.Ru.Question, A = q.Ru.A, B = q.Ru.B, C = q.Ru.C, D = q.Ru.D, Context = q.Ru.Context
        }
    };

    public int ImportLidAsFlashcards()
    {
        int added;
        lock (_lock) { added = ImportLidAsFlashcardsInternal(); }
        if (added > 0) PersistFireAndForget();
        return added;
    }

    private int ImportLidAsFlashcardsInternal()
    {
        const string listName = "LiD (Hessen — 310)";
        const string listDesc = "Leben in Deutschland — 300 общих вопросов + 10 вопросов Hessen";
        var targetList = _store.Lists.FirstOrDefault(l =>
            l.Name.Equals(listName, StringComparison.OrdinalIgnoreCase) ||
            l.Name.Equals("LiD (300 общих)", StringComparison.OrdinalIgnoreCase));
        if (targetList == null)
        {
            targetList = new FlashcardList { Name = listName, Description = listDesc };
            _store.Lists.Add(targetList);
        }
        else
        {
            targetList.Name = listName;
            targetList.Description = listDesc;
        }

        var addedCount = 0;
        foreach (var q in _lidQuestions)
        {
            var front = $"[LiD #{q.Num}] {q.Question}";
            var existing = _store.Cards.FirstOrDefault(c => c.Front.Equals(front, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!existing.ListIds.Contains(targetList.Id)) { existing.ListIds.Add(targetList.Id); addedCount++; }
                continue;
            }
            var correctDe = q.GetCorrectAnswerText();
            var correctRu = q.GetCorrectAnswerRuText();
            var questionRu = q.Ru?.Question ?? string.Empty;
            var backParts = new List<string> { $"✓ {correctDe}" };
            if (!string.IsNullOrWhiteSpace(correctRu)) backParts.Add($"({correctRu})");
            if (!string.IsNullOrWhiteSpace(questionRu)) backParts.Add($"Вопрос: {questionRu}");
            _store.Cards.Add(new Flashcard
            {
                Front = front,
                Back = string.Join(" — ", backParts),
                ListIds = [targetList.Id],
                CreatedAt = DateTime.UtcNow
            });
            addedCount++;
        }
        return addedCount;
    }

    public List<FlashcardList> GetLists()
    {
        lock (_lock) { return _store.Lists.Select(l => new FlashcardList { Id = l.Id, Name = l.Name, Description = l.Description }).ToList(); }
    }

    public List<Flashcard> GetCards()
    {
        lock (_lock)
        {
            return _store.Cards.OrderByDescending(c => c.CreatedAt)
                .Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList();
        }
    }

    public FlashcardList AddList(string name, string description = "")
    {
        FlashcardList newList;
        lock (_lock)
        {
            newList = new FlashcardList { Name = name.Trim(), Description = description.Trim() };
            _store.Lists.Add(newList);
        }
        PersistFireAndForget();
        return newList;
    }

    public void DeleteList(Guid listId)
    {
        lock (_lock)
        {
            _store.Lists.RemoveAll(l => l.Id == listId);
            foreach (var card in _store.Cards) card.ListIds.Remove(listId);
        }
        PersistFireAndForget();
    }

    public Flashcard AddCard(string front, string back, IEnumerable<Guid> listIds)
    {
        Flashcard card;
        lock (_lock)
        {
            card = new Flashcard { Front = front.Trim(), Back = back.Trim(), ListIds = listIds.Distinct().ToList(), CreatedAt = DateTime.UtcNow };
            _store.Cards.Add(card);
        }
        PersistFireAndForget();
        return card;
    }

    public void UpdateCard(Guid id, string front, string back, IEnumerable<Guid> listIds)
    {
        lock (_lock)
        {
            var card = _store.Cards.FirstOrDefault(c => c.Id == id);
            if (card == null) return;
            card.Front = front.Trim();
            card.Back = back.Trim();
            card.ListIds = listIds.Distinct().ToList();
        }
        PersistFireAndForget();
    }

    public void DeleteCard(Guid cardId)
    {
        lock (_lock) { _store.Cards.RemoveAll(c => c.Id == cardId); }
        PersistFireAndForget();
    }

    public List<Flashcard> GetRandomCards(IEnumerable<Guid>? filterListIds, int count)
    {
        lock (_lock)
        {
            var filterSet = filterListIds?.ToHashSet();
            IEnumerable<Flashcard> query = _store.Cards;
            if (filterSet != null && filterSet.Count > 0)
                query = query.Where(c => c.ListIds.Any(id => filterSet.Contains(id)));
            var filtered = query.ToList();
            var takeCount = Math.Clamp(count, 1, Math.Max(1, filtered.Count));
            return filtered.OrderBy(_ => Random.Shared.Next()).Take(takeCount)
                .Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList();
        }
    }

    private class GistSettings
    {
        public string GistId { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
    }
}
