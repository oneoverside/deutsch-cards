using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.JSInterop;
using DeutschCards.Client.Models;

namespace DeutschCards.Client.Services;

// Браузерная версия FlashcardService для GitHub Pages:
// - стартовые данные грузятся из wwwroot/data/*.json (статика)
// - все изменения сохраняются в localStorage (офлайн-кэш на устройстве)
// - автоматическая синхронизация через общее облачное хранилище Supabase (одна база для всех заходящих, без логина)
public class ClientFlashcardService
{
    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private readonly Lock _lock = new();
    private FlashcardDataStore _store = new();
    private List<LidQuestion> _lidQuestions = new();
    private List<TelcCard> _telcCards = new();
    private bool _initialized;

    private const string StoreKey = "deutschcards_store_v1";
    private const string LidKey = "deutschcards_lid_v1";

    // Версия статичных данных: менять при обновлении JSON в wwwroot/data,
    // иначе браузер отдаст закэшированный старый файл.
    private const string DataVersion = "v2";

    // Общее облако (Supabase, бесплатный тариф).
    // Publishable-ключ публичный по дизайну — его можно вшивать в клиентский код.
    private const string SupabaseUrl = "https://xlrphjbuqvrqjpygjtqe.supabase.co";
    private const string SupabaseKey = "sb_publishable_-wdSH2YFqyT5vI-sEQsyvw__QMKq3DX";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private string _cloudStatus = "Облако: подключение…";
    public string CloudStatus
    {
        get => _cloudStatus;
        private set { _cloudStatus = value; try { SyncChanged?.Invoke(); } catch { } }
    }
    public bool CloudOk { get; private set; }
    public DateTime? LastCloudSync { get; private set; }

    /// <summary>Срабатывает при каждом изменении статуса синхронизации (для обновления индикатора).</summary>
    public event Action? SyncChanged;

    private CancellationTokenSource? _pushCts;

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
            var seedStore = await _http.GetFromJsonAsync<FlashcardDataStore>($"data/flashcards.json?v={DataVersion}", JsonOptions);
            if (seedStore != null && (seedStore.Lists.Count > 0 || seedStore.Cards.Count > 0))
                _store = seedStore;
        }
        catch { /* fallback к SeedDefaultData ниже */ }

        try
        {
            var lid = await _http.GetFromJsonAsync<List<LidQuestion>>($"data/lid_questions.json?v={DataVersion}", JsonOptions);
            if (lid != null && lid.Count > 0)
                _lidQuestions = lid
                    .Where(q => !q.Num.Contains('-') || q.Num.StartsWith("HE-", StringComparison.OrdinalIgnoreCase))
                    .ToList();
        }
        catch { }

        try
        {
            var telc = await _http.GetFromJsonAsync<List<TelcCard>>($"data/telc_a1.json?v={DataVersion}", JsonOptions);
            if (telc != null && telc.Count > 0)
                _telcCards = telc.Where(c => !string.IsNullOrWhiteSpace(c.De) && !string.IsNullOrWhiteSpace(c.Ru)).ToList();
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
        }
        catch { }

        MigrateLegacyTelcMarks();

        // 3. Общее облако: если там есть данные — они главные (одна база для всех устройств)
        await TryPullCloudAsync();

        MigrateLegacyTelcMarks();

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
                Cards = _store.Cards.Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList(),
                Sessions = _store.Sessions.Select(CloneSession).ToList(),
                TelcKnownDeRu = [.._store.TelcKnownDeRu],
                TelcKnownRuDe = [.._store.TelcKnownRuDe],
                TelcMarks = _store.TelcMarks.ToDictionary(kv => kv.Key,
                    kv => new TelcMark { DeRu = kv.Value.DeRu, RuDe = kv.Value.RuDe, Priority = kv.Value.Priority })
            };
            snapshotLid = _lidQuestions.Select(CloneLidQuestion).ToList();
        }

        try
        {
            await _js.InvokeVoidAsync("localStorage.setItem", StoreKey, JsonSerializer.Serialize(snapshotStore, JsonOptions));
            await _js.InvokeVoidAsync("localStorage.setItem", LidKey, JsonSerializer.Serialize(snapshotLid, JsonOptions));
        }
        catch { }

        SchedulePush();
    }

    private void PersistFireAndForget()
    {
        _ = PersistAsync();
    }

    // ---------- общее облако (Supabase): автозагрузка при старте, автопуш после правок ----------

    private void SchedulePush()
    {
        try { _pushCts?.Cancel(); }
        catch { }
        _pushCts = new CancellationTokenSource();
        var ct = _pushCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, ct);
                await PushToCloudAsync();
            }
            catch { }
        });
    }

    private void AddSupabaseHeaders(HttpRequestMessage req)
    {
        req.Headers.Add("apikey", SupabaseKey);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", SupabaseKey);
    }

    /// <summary>Отправить текущие данные в общее облако (вызывается автоматически после правок).</summary>
    public async Task<string> PushToCloudAsync()
    {
        FlashcardDataStore snapshotStore;
        List<LidQuestion> snapshotLid;
        lock (_lock)
        {
            snapshotStore = new FlashcardDataStore
            {
                Lists = _store.Lists.Select(l => new FlashcardList { Id = l.Id, Name = l.Name, Description = l.Description }).ToList(),
                Cards = _store.Cards.Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList(),
                Sessions = _store.Sessions.Select(CloneSession).ToList(),
                TelcKnownDeRu = [.._store.TelcKnownDeRu],
                TelcKnownRuDe = [.._store.TelcKnownRuDe],
                TelcMarks = _store.TelcMarks.ToDictionary(kv => kv.Key,
                    kv => new TelcMark { DeRu = kv.Value.DeRu, RuDe = kv.Value.RuDe, Priority = kv.Value.Priority })
            };
            snapshotLid = _lidQuestions.Select(CloneLidQuestion).ToList();
        }

        try
        {
            var payload = new
            {
                id = 1,
                data = new { store = snapshotStore, lid = snapshotLid },
                updated_at = DateTime.UtcNow.ToString("o")
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{SupabaseUrl}/rest/v1/app_state");
            AddSupabaseHeaders(req);
            req.Headers.Add("Prefer", "resolution=merge-duplicates");
            req.Content = JsonContent.Create(payload, options: JsonOptions);
            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync();
                CloudOk = false;
                CloudStatus = $"Облако: ошибка отправки ({(int)resp.StatusCode}). {err[..Math.Min(120, err.Length)]}";
                return CloudStatus;
            }

            LastCloudSync = DateTime.Now;
            CloudOk = true;
            CloudStatus = $"Облако: синхронизировано ✓ ({LastCloudSync:HH:mm:ss})";
        }
        catch (Exception ex)
        {
            CloudOk = false;
            CloudStatus = $"Облако: нет связи — данные сохранены локально ({ex.Message})";
        }

        return CloudStatus;
    }

    /// <summary>Загрузить общие данные из облака (автоматически при старте и по кнопке).</summary>
    public async Task<string> PullFromCloudAsync()
    {
        return await TryPullCloudAsync();
    }

    private async Task<string> TryPullCloudAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{SupabaseUrl}/rest/v1/app_state?select=data&id=eq.1");
            AddSupabaseHeaders(req);
            req.Headers.Add("Accept", "application/json");
            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync();
                CloudOk = false;
                CloudStatus = err.Contains("app_state", StringComparison.OrdinalIgnoreCase)
                    ? "Облако: таблица app_state не найдена — выполните SQL из инструкции"
                    : $"Облако: ошибка загрузки ({(int)resp.StatusCode})";
                return CloudStatus;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.GetArrayLength() == 0)
            {
                // В облаке пусто (первый запуск): отправляем туда локальные данные
                return await PushToCloudAsync();
            }

            var dataEl = doc.RootElement[0].GetProperty("data");
            var applied = false;

            if (dataEl.ValueKind == JsonValueKind.Object && dataEl.TryGetProperty("store", out var storeEl))
            {
                var parsed = JsonSerializer.Deserialize<FlashcardDataStore>(storeEl.GetRawText(), JsonOptions);
                if (parsed != null && (parsed.Lists.Count > 0 || parsed.Cards.Count > 0))
                {
                    lock (_lock) { _store = parsed; }
                    applied = true;
                }
            }

            if (dataEl.ValueKind == JsonValueKind.Object && dataEl.TryGetProperty("lid", out var lidEl))
            {
                var parsed = JsonSerializer.Deserialize<List<LidQuestion>>(lidEl.GetRawText(), JsonOptions);
                if (parsed != null && parsed.Count > 0)
                {
                    lock (_lock) { _lidQuestions = parsed; }
                    applied = true;
                }
            }

            if (applied)
            {
                try
                {
                    FlashcardDataStore snapshotStore;
                    List<LidQuestion> snapshotLid;
                    lock (_lock)
                    {
                        snapshotStore = new FlashcardDataStore
                        {
                            Lists = _store.Lists.Select(l => new FlashcardList { Id = l.Id, Name = l.Name, Description = l.Description }).ToList(),
                            Cards = _store.Cards.Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList(),
                            Sessions = _store.Sessions.Select(CloneSession).ToList(),
                            TelcKnownDeRu = [.._store.TelcKnownDeRu],
                            TelcKnownRuDe = [.._store.TelcKnownRuDe],
                            TelcMarks = _store.TelcMarks.ToDictionary(kv => kv.Key,
                                kv => new TelcMark { DeRu = kv.Value.DeRu, RuDe = kv.Value.RuDe, Priority = kv.Value.Priority })
                        };
                        snapshotLid = _lidQuestions.Select(CloneLidQuestion).ToList();
                    }
                    await _js.InvokeVoidAsync("localStorage.setItem", StoreKey, JsonSerializer.Serialize(snapshotStore, JsonOptions));
                    await _js.InvokeVoidAsync("localStorage.setItem", LidKey, JsonSerializer.Serialize(snapshotLid, JsonOptions));
                }
                catch { }

                LastCloudSync = DateTime.Now;
                CloudOk = true;
                CloudStatus = $"Облако: загружено ✓ ({LastCloudSync:HH:mm:ss})";
            }
            else
            {
                CloudOk = true;
                CloudStatus = "Облако пустое — работаем локально, изменения отправятся автоматически";
            }
        }
        catch (Exception ex)
        {
            CloudOk = false;
            CloudStatus = $"Облако: нет связи — работаем локально ({ex.Message})";
        }

        return CloudStatus;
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

    public List<TelcCard> GetTelcCards()
    {
        lock (_lock)
        {
            return _telcCards.Select(c => new TelcCard { De = c.De, Ru = c.Ru, Topics = [..c.Topics] }).ToList();
        }
    }

    public List<TelcCard> GetRandomTelcCards(int count)
    {
        lock (_lock)
        {
            if (_telcCards.Count == 0) return new();
            return _telcCards.OrderBy(_ => Random.Shared.Next())
                .Take(Math.Clamp(count, 1, _telcCards.Count))
                .Select(c => new TelcCard { De = c.De, Ru = c.Ru, Topics = [..c.Topics] }).ToList();
        }
    }

    // ---------- метки «знаю» для telc, отдельно по направлениям ----------

    public static string TelcKey(TelcCard c) => c.De + "\n" + c.Ru;
    public static string TelcKey(string de, string ru) => de + "\n" + ru;

    public List<string> GetTelcKnown(string dir)
    {
        lock (_lock)
        {
            var marks = _store.TelcMarks;
            return marks.Where(kv => (dir == "rude" ? kv.Value.RuDe : kv.Value.DeRu) >= 2)
                .Select(kv => kv.Key).ToList();
        }
    }

    public Dictionary<string, TelcMark> GetTelcMarks()
    {
        lock (_lock)
        {
            return _store.TelcMarks.ToDictionary(kv => kv.Key,
                kv => new TelcMark { DeRu = kv.Value.DeRu, RuDe = kv.Value.RuDe, Priority = kv.Value.Priority });
        }
    }

    public void SetTelcGrade(string key, string dir, int grade)
    {
        lock (_lock)
        {
            grade = Math.Clamp(grade, 0, 3);
            if (!_store.TelcMarks.TryGetValue(key, out var m))
            {
                m = new TelcMark();
                _store.TelcMarks[key] = m;
            }
            if (dir == "rude") m.RuDe = grade; else m.DeRu = grade;
            if (m.DeRu == 0 && m.RuDe == 0 && !m.Priority)
                _store.TelcMarks.Remove(key);
        }
        PersistFireAndForget();
    }

    public void ToggleTelcPriority(string key)
    {
        lock (_lock)
        {
            if (!_store.TelcMarks.TryGetValue(key, out var m))
            {
                m = new TelcMark();
                _store.TelcMarks[key] = m;
            }
            m.Priority = !m.Priority;
            if (m.DeRu == 0 && m.RuDe == 0 && !m.Priority)
                _store.TelcMarks.Remove(key);
        }
        PersistFireAndForget();
    }

    /// <summary>Разовый перенос старых бинарных меток «знаю» в шкалу 0–3.</summary>
    private void MigrateLegacyTelcMarks()
    {
        bool changed;
        lock (_lock)
        {
            changed = _store.TelcKnownDeRu.Count > 0 || _store.TelcKnownRuDe.Count > 0;
            foreach (var k in _store.TelcKnownDeRu)
            {
                if (!_store.TelcMarks.TryGetValue(k, out var m))
                    _store.TelcMarks[k] = new TelcMark { DeRu = 3 };
                else if (m.DeRu < 3)
                    m.DeRu = 3;
            }
            foreach (var k in _store.TelcKnownRuDe)
            {
                if (!_store.TelcMarks.TryGetValue(k, out var m))
                    _store.TelcMarks[k] = new TelcMark { RuDe = 3 };
                else if (m.RuDe < 3)
                    m.RuDe = 3;
            }
            _store.TelcKnownDeRu.Clear();
            _store.TelcKnownRuDe.Clear();
        }
        if (changed)
            PersistFireAndForget();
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

    // ---------- сессии повторений (продолжить / удалить, по завершении удаляются сами) ----------

    public List<StudySession> GetSessions()
    {
        lock (_lock)
        {
            return _store.Sessions.OrderByDescending(s => s.UpdatedAt).Select(CloneSession).ToList();
        }
    }

    public StudySession? GetSession(Guid id)
    {
        lock (_lock)
        {
            var s = _store.Sessions.FirstOrDefault(x => x.Id == id);
            return s == null ? null : CloneSession(s);
        }
    }

    public StudySession CreateSession(string kind, string title, List<string> itemKeys)
    {
        StudySession created;
        lock (_lock)
        {
            created = new StudySession
            {
                Kind = kind,
                Title = title,
                ItemKeys = itemKeys.ToList(),
                CurrentIndex = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _store.Sessions.Add(created);
            created = CloneSession(created);
        }
        PersistFireAndForget();
        return created;
    }

    public void UpdateSessionProgress(Guid id, int index, Dictionary<string, string>? answers = null)
    {
        lock (_lock)
        {
            var s = _store.Sessions.FirstOrDefault(x => x.Id == id);
            if (s == null) return;
            s.CurrentIndex = index;
            if (answers != null) s.Answers = new Dictionary<string, string>(answers);
            s.UpdatedAt = DateTime.UtcNow;
        }
        PersistFireAndForget();
    }

    public void DeleteSession(Guid id)
    {
        lock (_lock) { _store.Sessions.RemoveAll(x => x.Id == id); }
        PersistFireAndForget();
    }

    private static StudySession CloneSession(StudySession s) => new()
    {
        Id = s.Id,
        Kind = s.Kind,
        Title = s.Title,
        ItemKeys = [..s.ItemKeys],
        CurrentIndex = s.CurrentIndex,
        Answers = new Dictionary<string, string>(s.Answers),
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt
    };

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
}
