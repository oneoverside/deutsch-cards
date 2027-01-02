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
    private List<TelcCard> _oralCards = new();
    private Dictionary<string, List<BaseWordEntry>>? _baseWordsCache;
    private List<KataItem>? _katasCache;
    private bool _initialized;

    private const string StoreKey = "deutschcards_store_v1";
    private const string LidKey = "deutschcards_lid_v1";

    // Версия статичных данных: менять при обновлении JSON в wwwroot/data,
    // иначе браузер отдаст закэшированный старый файл.
    private const string DataVersion = "v11";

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

    /// <summary>Срабатывает, когда фоновая загрузка из облака обновила данные.</summary>
    public event Action? DataChanged;

    private CancellationTokenSource? _pushCts;
    private Task? _initTask;
    private int _localMutationVersion;

    public ClientFlashcardService(HttpClient http, IJSRuntime js)
    {
        _http = http;
        _js = js;
    }

    public Task InitAsync()
    {
        if (_initialized) return Task.CompletedTask;
        return _initTask ??= InitCoreAsync();
    }

    private async Task InitCoreAsync()
    {
        var hasLocalStore = false;
        var hasLocalLid = false;

        // 1. Сначала мгновенно читаем локальный кэш из localStorage — при повторных входах
        //    это позволяет не качать 1.6 МБ lid_questions.json и не ждать сеть до первого показа.
        try
        {
            var localStoreTask = _js.InvokeAsync<string?>("localStorage.getItem", StoreKey).AsTask();
            var localLidTask = _js.InvokeAsync<string?>("localStorage.getItem", LidKey).AsTask();
            await Task.WhenAll(localStoreTask, localLidTask);

            if (!string.IsNullOrWhiteSpace(localStoreTask.Result))
            {
                var parsed = ParseStoreWithMigration(localStoreTask.Result);
                if (HasStoreData(parsed))
                {
                    lock (_lock) { _store = parsed; }
                    hasLocalStore = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(localLidTask.Result))
            {
                var parsedLid = JsonSerializer.Deserialize<List<LidQuestion>>(localLidTask.Result, JsonOptions);
                if (parsedLid != null && parsedLid.Count > 0)
                {
                    lock (_lock) { _lidQuestions = parsedLid; }
                    hasLocalLid = true;
                }
            }
        }
        catch { }

        // 2. Недостающие статичные файлы загружаем параллельно
        var loadTasks = new List<Task>
        {
            LoadStaticTelcAsync(),
            LoadStaticOralAsync()
        };
        if (!hasLocalStore)
        {
            loadTasks.Add(LoadStaticStoreAsync());
            loadTasks.Add(LoadStaticSentencesAsync());
        }
        if (!hasLocalLid)
        {
            loadTasks.Add(LoadStaticLidAsync());
        }
        await Task.WhenAll(loadTasks);

        lock (_lock)
        {
            if (!HasStoreData(_store))
                SeedDefaultData();
        }

        _initialized = true;

        // 3. Общее облако: если локальный кэш уже есть — синхронизируемся в фоне (страница откроется мгновенно);
        //    если это первый вход на устройстве — ждём облако (с таймаутом 5 с), чтобы сразу подтянуть базу.
        if (hasLocalStore)
        {
            _ = TryPullCloudAsync(skipIfMutatedLocally: true);
        }
        else
        {
            await TryPullCloudAsync(skipIfMutatedLocally: true, timeoutMs: 5000);
        }
    }

    private async Task LoadStaticStoreAsync()
    {
        try
        {
            var seedStore = await _http.GetFromJsonAsync<FlashcardDataStore>($"data/flashcards.json?v={DataVersion}", JsonOptions);
            if (seedStore != null && HasStoreData(seedStore))
            {
                lock (_lock)
                {
                    if (!HasStoreData(_store)) _store = seedStore;
                }
            }
        }
        catch { }
    }

    private async Task LoadStaticSentencesAsync()
    {
        try
        {
            var sent = await _http.GetFromJsonAsync<List<TelcCard>>($"data/sentences_250.json?v={DataVersion}", JsonOptions);
            if (sent != null && sent.Count > 0)
            {
                var cleaned = sent.Where(c => !string.IsNullOrWhiteSpace(c.De) && !string.IsNullOrWhiteSpace(c.Ru)).ToList();
                lock (_lock)
                {
                    if (_store.SentenceCards.Count == 0) _store.SentenceCards = cleaned;
                }
            }
        }
        catch { }
    }

    private async Task LoadStaticLidAsync()
    {
        try
        {
            var lid = await _http.GetFromJsonAsync<List<LidQuestion>>($"data/lid_questions.json?v={DataVersion}", JsonOptions);
            if (lid != null && lid.Count > 0)
            {
                var filtered = lid
                    .Where(q => !q.Num.Contains('-') || q.Num.StartsWith("HE-", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                lock (_lock)
                {
                    if (_lidQuestions.Count == 0) _lidQuestions = filtered;
                }
            }
        }
        catch { }
    }

    private async Task LoadStaticTelcAsync()
    {
        try
        {
            var telc = await _http.GetFromJsonAsync<List<TelcCard>>($"data/telc_a1.json?v={DataVersion}", JsonOptions);
            if (telc != null && telc.Count > 0)
            {
                var cleaned = telc.Where(c => !string.IsNullOrWhiteSpace(c.De) && !string.IsNullOrWhiteSpace(c.Ru)).ToList();
                lock (_lock) { _telcCards = cleaned; }
            }
        }
        catch { }
    }

    private async Task LoadStaticOralAsync()
    {
        try
        {
            var oral = await _http.GetFromJsonAsync<List<TelcCard>>($"data/telc_oral.json?v={DataVersion}", JsonOptions);
            if (oral != null && oral.Count > 0)
            {
                var cleaned = oral.Where(c => !string.IsNullOrWhiteSpace(c.De) && !string.IsNullOrWhiteSpace(c.Ru)).ToList();
                lock (_lock) { _oralCards = cleaned; }
            }
        }
        catch { }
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

    private static bool HasStoreData(FlashcardDataStore s) =>
        s.Lists.Count > 0 || s.Cards.Count > 0 || s.SentenceCards.Count > 0 || s.TelcMarks.Count > 0 || s.Sessions.Count > 0 || s.KataStates.Count > 0;

    private FlashcardDataStore CreateStoreSnapshotUnsafe() => new()
    {
        Lists = _store.Lists.Select(l => new FlashcardList { Id = l.Id, Name = l.Name, Description = l.Description }).ToList(),
        Cards = _store.Cards.Select(c => new Flashcard { Id = c.Id, Front = c.Front, Back = c.Back, ListIds = [..c.ListIds], CreatedAt = c.CreatedAt }).ToList(),
        Sessions = _store.Sessions.Select(CloneSession).ToList(),
        TelcMarks = _store.TelcMarks.ToDictionary(kv => kv.Key, kv => CloneTelcMark(kv.Value)),
        TelcTiming = new TelcTiming
        {
            ConfBase = _store.TelcTiming.ConfBase,
            UnsureBase = _store.TelcTiming.UnsureBase,
            PerRu = _store.TelcTiming.PerRu,
            PerDe = _store.TelcTiming.PerDe
        },
        SentenceCards = _store.SentenceCards
            .Select(c => new TelcCard { De = c.De, Ru = c.Ru, Topics = [..c.Topics], AgeLevel = c.AgeLevel })
            .ToList(),
        KataStates = _store.KataStates.ToDictionary(
            kv => kv.Key,
            kv => new KataProgress
            {
                Box = kv.Value.Box,
                LastCheckedUtc = kv.Value.LastCheckedUtc,
                Scores = [..kv.Value.Scores],
                RepeatCount = kv.Value.RepeatCount,
                LastScoredDay = kv.Value.LastScoredDay,
                CustomRu = kv.Value.CustomRu,
                CustomDe = kv.Value.CustomDe,
                CustomAgeLevel = kv.Value.CustomAgeLevel,
                CustomBranch = kv.Value.CustomBranch
            })
    };

    private async Task PersistAsync()
    {
        FlashcardDataStore snapshotStore;
        List<LidQuestion> snapshotLid;
        lock (_lock)
        {
            snapshotStore = CreateStoreSnapshotUnsafe();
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
        Interlocked.Increment(ref _localMutationVersion);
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
            snapshotStore = CreateStoreSnapshotUnsafe();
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
        return await TryPullCloudAsync(skipIfMutatedLocally: false);
    }

    private async Task<string> TryPullCloudAsync(bool skipIfMutatedLocally = false, int? timeoutMs = null)
    {
        var versionAtStart = Volatile.Read(ref _localMutationVersion);
        try
        {
            using var cts = timeoutMs.HasValue ? new CancellationTokenSource(timeoutMs.Value) : null;
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{SupabaseUrl}/rest/v1/app_state?select=data&id=eq.1");
            AddSupabaseHeaders(req);
            req.Headers.Add("Accept", "application/json");
            var resp = cts != null
                ? await _http.SendAsync(req, cts.Token)
                : await _http.SendAsync(req);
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

            if (skipIfMutatedLocally && Volatile.Read(ref _localMutationVersion) != versionAtStart)
            {
                // Пока шёл стартовый запрос, пользователь уже успел внести правки локально — не затираем их.
                return CloudStatus;
            }

            var dataEl = doc.RootElement[0].GetProperty("data");
            var applied = false;

            if (dataEl.ValueKind == JsonValueKind.Object && dataEl.TryGetProperty("store", out var storeEl))
            {
                var parsed = ParseStoreWithMigration(storeEl.GetRawText());
                if (HasStoreData(parsed))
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
                        snapshotStore = CreateStoreSnapshotUnsafe();
                        snapshotLid = _lidQuestions.Select(CloneLidQuestion).ToList();
                    }
                    await _js.InvokeVoidAsync("localStorage.setItem", StoreKey, JsonSerializer.Serialize(snapshotStore, JsonOptions));
                    await _js.InvokeVoidAsync("localStorage.setItem", LidKey, JsonSerializer.Serialize(snapshotLid, JsonOptions));
                }
                catch { }

                LastCloudSync = DateTime.Now;
                CloudOk = true;
                CloudStatus = $"Облако: загружено ✓ ({LastCloudSync:HH:mm:ss})";
                try { DataChanged?.Invoke(); } catch { }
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

    public List<TelcCard> GetSentenceCards()
    {
        lock (_lock)
        {
            return _store.SentenceCards
                .Select(c => new TelcCard { De = c.De, Ru = c.Ru, Topics = [..c.Topics], AgeLevel = c.AgeLevel })
                .ToList();
        }
    }

    public bool AddSentenceCard(string ru, string de, IEnumerable<string>? topics = null, string? ageLevel = null)
    {
        var cleanRu = ru.Trim();
        var cleanDe = de.Trim();
        if (string.IsNullOrWhiteSpace(cleanRu) || string.IsNullOrWhiteSpace(cleanDe))
            return false;

        var cleanTopics = (topics ?? [])
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var cleanAge = (ageLevel ?? string.Empty).Trim();

        lock (_lock)
        {
            if (_store.SentenceCards.Any(c =>
                c.De.Equals(cleanDe, StringComparison.OrdinalIgnoreCase) &&
                c.Ru.Equals(cleanRu, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            _store.SentenceCards.Insert(0, new TelcCard
            {
                De = cleanDe,
                Ru = cleanRu,
                Topics = cleanTopics,
                AgeLevel = cleanAge
            });
        }
        PersistFireAndForget();
        return true;
    }

    public bool UpdateSentenceCard(string oldDe, string oldRu, string newRu, string newDe, IEnumerable<string>? topics = null, string? ageLevel = null)
    {
        var cleanRu = newRu.Trim();
        var cleanDe = newDe.Trim();
        if (string.IsNullOrWhiteSpace(cleanRu) || string.IsNullOrWhiteSpace(cleanDe))
            return false;

        var cleanTopics = (topics ?? [])
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var cleanAge = (ageLevel ?? string.Empty).Trim();

        lock (_lock)
        {
            var idx = _store.SentenceCards.FindIndex(c => c.De == oldDe && c.Ru == oldRu);
            if (idx < 0) return false;

            // Не даём создать дубль другой карточки
            if (_store.SentenceCards.Where((_, i) => i != idx).Any(c =>
                c.De.Equals(cleanDe, StringComparison.OrdinalIgnoreCase) &&
                c.Ru.Equals(cleanRu, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var oldKey = "sent:\n" + oldDe + "\n" + oldRu;
            var newKey = "sent:\n" + cleanDe + "\n" + cleanRu;
            if (oldKey != newKey && _store.TelcMarks.Remove(oldKey, out var existingMark))
            {
                _store.TelcMarks.TryAdd(newKey, existingMark);
            }

            _store.SentenceCards[idx] = new TelcCard
            {
                De = cleanDe,
                Ru = cleanRu,
                Topics = cleanTopics,
                AgeLevel = cleanAge
            };
        }
        PersistFireAndForget();
        return true;
    }

    public void DeleteSentenceCard(string de, string ru)
    {
        var changed = false;
        lock (_lock)
        {
            var removed = _store.SentenceCards.RemoveAll(c => c.De == de && c.Ru == ru);
            if (removed > 0)
            {
                _store.TelcMarks.Remove("sent:\n" + de + "\n" + ru);
                changed = true;
            }
        }
        if (changed) PersistFireAndForget();
    }

    /// <summary>Список «telc устно-письменно»: отдельная очередь FSRS (ключи с префиксом oral:).</summary>
    public List<TelcCard> GetOralCards()
    {
        lock (_lock)
        {
            return _oralCards.Select(c => new TelcCard { De = c.De, Ru = c.Ru, Topics = [..c.Topics] }).ToList();
        }
    }

    private MockExamData? _mockExam;

    /// <summary>Полный пробный экзамен telc A1 (Übungstest 1). Кэшируется после первой загрузки.</summary>
    public async Task<MockExamData?> GetMockExamAsync()
    {
        if (_mockExam != null) return _mockExam;
        try
        {
            var data = await _http.GetFromJsonAsync<MockExamData>($"data/mock_a1.json?v={DataVersion}", JsonOptions);
            if (data != null) _mockExam = data;
        }
        catch { }
        return _mockExam;
    }

    // ---------- метки «знаю» для telc, отдельно по направлениям ----------

    public static string TelcKey(TelcCard c) => c.De + "\n" + c.Ru;
    public static string TelcKey(string de, string ru) => de + "\n" + ru;

    public Dictionary<string, TelcMark> GetTelcMarks()
    {
        lock (_lock)
        {
            return _store.TelcMarks.ToDictionary(kv => kv.Key, kv => CloneTelcMark(kv.Value));
        }
    }

    public TelcTiming GetTelcTiming()
    {
        lock (_lock)
        {
            var t = _store.TelcTiming;
            return new TelcTiming { ConfBase = t.ConfBase, UnsureBase = t.UnsureBase, PerRu = t.PerRu, PerDe = t.PerDe };
        }
    }

    public void SaveTelcTiming(double confBase, double unsureBase, double perRu, double perDe)
    {
        lock (_lock)
        {
            _store.TelcTiming.ConfBase = Math.Max(0, confBase);
            _store.TelcTiming.UnsureBase = Math.Max(_store.TelcTiming.ConfBase, unsureBase);
            _store.TelcTiming.PerRu = Math.Max(0, perRu);
            _store.TelcTiming.PerDe = Math.Max(0, perDe);
        }
        PersistFireAndForget();
    }

    /// <summary>FSRS-повторение: grade 1=Again … 4=Easy. Пересчитывает D/S/LastUtc.</summary>
    public void SetTelcGrade(string key, string dir, int grade)
    {
        grade = Math.Clamp(grade, 1, 4);
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (!_store.TelcMarks.TryGetValue(key, out var m))
            {
                m = new TelcMark();
                _store.TelcMarks[key] = m;
            }
            var st = dir == "rude" ? m.Ru : m.De;
            if (st.IsNew)
            {
                st.D = Fsrs.InitDifficulty(grade);
                st.S = Fsrs.InitStability(grade);
            }
            else
            {
                var elapsedDays = Math.Max(0, (now - st.LastUtc).TotalDays);
                var r = Fsrs.Retrievability(st.S, elapsedDays);
                var d = Fsrs.UpdateDifficulty(st.D, grade);
                st.S = grade == 1
                    ? Fsrs.UpdateForgetStability(st.S, d, r)
                    : Fsrs.UpdateRecallStability(st.S, d, r, grade);
                st.D = d;
            }
            st.LastUtc = now;
            st.LastGrade = grade;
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
            if (m is { De.LastGrade: 0, Ru.LastGrade: 0, Priority: false })
                _store.TelcMarks.Remove(key);
        }
        PersistFireAndForget();
    }

    // ---------- чтение FSRS-состояния для UI ----------

    public static FsrsState TelcState(TelcMark m, string dir) => dir == "rude" ? m.Ru : m.De;

    /// <summary>Текущая вероятность вспомнить (0..1). У новых слов — 0.</summary>
    public static double TelcR(TelcMark? m, string dir, DateTime now)
    {
        if (m == null) return 0;
        var st = TelcState(m, dir);
        if (st.IsNew) return 0;
        return Fsrs.Retrievability(st.S, Math.Max(0, (now - st.LastUtc).TotalDays));
    }

    /// <summary>Дата следующего повтора. У новых слов — DateTime.MinValue.</summary>
    public static DateTime TelcDueUtc(TelcMark? m, string dir)
    {
        if (m == null) return DateTime.MinValue;
        var st = TelcState(m, dir);
        return st.IsNew ? DateTime.MinValue : Fsrs.DueUtc(st.LastUtc, st.S);
    }

    public static bool TelcIsDue(TelcMark? m, string dir, DateTime now) => TelcDueUtc(m, dir) <= now;

    public static bool TelcIsMature(TelcMark? m, string dir)
    {
        if (m == null) return false;
        var st = TelcState(m, dir);
        return !st.IsNew && st.S >= Fsrs.MatureStabilityDays;
    }

    private static TelcMark CloneTelcMark(TelcMark m) => new()
    {
        De = CloneFsrs(m.De),
        Ru = CloneFsrs(m.Ru),
        Priority = m.Priority
    };

    private static FsrsState CloneFsrs(FsrsState s) => new()
    {
        D = s.D,
        S = s.S,
        LastUtc = s.LastUtc,
        LastGrade = s.LastGrade
    };

    /// <summary>Старая форма TelcMark (до FSRS): шкала 0–3.</summary>
    private sealed class LegacyTelcMark
    {
        public int DeRu { get; set; }
        public int RuDe { get; set; }
        public bool Priority { get; set; }
    }

    /// <summary>Старая форма хранилища (до FSRS): бинарные списки + шкала 0–3.</summary>
    private sealed class LegacyStore
    {
        public List<FlashcardList> Lists { get; set; } = new();
        public List<Flashcard> Cards { get; set; } = new();
        public List<StudySession> Sessions { get; set; } = new();
        public List<string> TelcKnownDeRu { get; set; } = new();
        public List<string> TelcKnownRuDe { get; set; } = new();
        public Dictionary<string, LegacyTelcMark> TelcMarks { get; set; } = new();
    }

    private static void ApplyLegacyMark(Dictionary<string, TelcMark> marks, string key, string dir, int oldGrade, bool priority, DateTime now)
    {
        var isNew = !marks.TryGetValue(key, out var m);
        if (isNew && oldGrade <= 0 && !priority)
            return; // нечего хранить
        m ??= new TelcMark();
        if (isNew) marks[key] = m;
        // Старая шкала 0–3 → FSRS-оценки 1–4 (Again..Easy), бинарное «знаю» = 3 → Easy.
        var g = Math.Clamp(oldGrade + 1, 1, 4);
        var st = dir == "rude" ? m.Ru : m.De;
        if (!st.IsNew) return; // актуальное FSRS-состояние уже есть — legacy-конверсией не затираем
        st.D = Fsrs.InitDifficulty(g);
        st.S = Fsrs.InitStability(g);
        st.LastUtc = now;
        st.LastGrade = g;
        m.Priority = m.Priority || priority;
    }

    /// <summary>
    /// Действительно ли JSON в старой (до-FSRS) форме? Смотрим сырой JSON:
    /// списки telcKnownDeRu/telcKnownRuDe либо свойства deRu/ruDe внутри меток.
    /// Обычная десериализация в LegacyStore для этого НЕ годится — новый формат
    /// тоже успешно «читается» туда (с нулевыми оценками) и раньше ошибочно
    /// triggers миграцию, затирая все метки на каждой загрузке.
    /// </summary>
    private static bool LooksLikeLegacyStore(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            bool HasNonEmptyArray(string name)
            {
                foreach (var p in root.EnumerateObject())
                {
                    if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == JsonValueKind.Array
                        && p.Value.GetArrayLength() > 0)
                        return true;
                }
                return false;
            }

            if (HasNonEmptyArray("telcKnownDeRu") || HasNonEmptyArray("telcKnownRuDe"))
                return true;

            foreach (var p in root.EnumerateObject())
            {
                if (!p.Name.Equals("telcMarks", StringComparison.OrdinalIgnoreCase)
                    || p.Value.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var kv in p.Value.EnumerateObject())
                {
                    if (kv.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var mp in kv.Value.EnumerateObject())
                    {
                        if (mp.Name.Equals("deRu", StringComparison.OrdinalIgnoreCase)
                            || mp.Name.Equals("ruDe", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// Разбор хранилища с миграцией: новая FSRS-форма читается напрямую.
    /// Внимание: старый JSON НЕ падает с ошибкой (лишние поля игнорируются),
    /// поэтому legacy-форму определяем явно и конвертируем в FSRS-состояния.
    /// </summary>
    private static FlashcardDataStore ParseStoreWithMigration(string json)
    {
        FlashcardDataStore? store = null;
        try { store = JsonSerializer.Deserialize<FlashcardDataStore>(json, JsonOptions); } catch (JsonException) { }
        LegacyStore? legacy = null;
        try { legacy = JsonSerializer.Deserialize<LegacyStore>(json, JsonOptions); } catch (JsonException) { }

        store ??= new FlashcardDataStore();
        if (legacy == null || !LooksLikeLegacyStore(json)) return store;

        if (store.Lists.Count == 0 && store.Cards.Count == 0
            && (legacy.Lists.Count > 0 || legacy.Cards.Count > 0))
        {
            // Новая форма не прочиталась, а в старой есть данные — забираем ядро оттуда.
            store.Lists = legacy.Lists;
            store.Cards = legacy.Cards;
            store.Sessions = legacy.Sessions;
        }

        var hasLegacyMarks = legacy.TelcKnownDeRu.Count > 0 || legacy.TelcKnownRuDe.Count > 0
            || legacy.TelcMarks.Count > 0;
        if (!hasLegacyMarks) return store;

        var now = DateTime.UtcNow;
        foreach (var k in legacy.TelcKnownDeRu)
            ApplyLegacyMark(store.TelcMarks, k, "deru", 3, false, now);
        foreach (var k in legacy.TelcKnownRuDe)
            ApplyLegacyMark(store.TelcMarks, k, "rude", 3, false, now);
        foreach (var (k, lm) in legacy.TelcMarks)
        {
            ApplyLegacyMark(store.TelcMarks, k, "deru", lm.DeRu, lm.Priority, now);
            ApplyLegacyMark(store.TelcMarks, k, "rude", lm.RuDe, lm.Priority, now);
        }
        return store;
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

    public async Task<Dictionary<string, List<BaseWordEntry>>> GetAllBaseWordsAsync()
    {
        if (_baseWordsCache != null) return _baseWordsCache;

        var files = new (string Key, string Path)[]
        {
            ("verbs", $"data/words_verbs.json?v={DataVersion}"),
            ("function", $"data/words_function.json?v={DataVersion}"),
            ("nouns", $"data/words_nouns.json?v={DataVersion}"),
            ("adjectives", $"data/words_adjectives.json?v={DataVersion}"),
        };

        var result = new Dictionary<string, List<BaseWordEntry>>();
        var tasks = files.Select(async f =>
        {
            try
            {
                var list = await _http.GetFromJsonAsync<List<BaseWordEntry>>(f.Path, JsonOptions);
                return (f.Key, list ?? new List<BaseWordEntry>());
            }
            catch
            {
                return (f.Key, new List<BaseWordEntry>());
            }
        });

        foreach (var (key, list) in await Task.WhenAll(tasks))
        {
            result[key] = list;
        }

        _baseWordsCache = result;
        return _baseWordsCache;
    }

    // ---------- Каты (метод ящиков 0..5, ручное перемещение + дата последней проверки) ----------

    public async Task<List<KataItem>> GetKatasAsync()
    {
        if (_katasCache != null) return _katasCache;
        try
        {
            var list = await _http.GetFromJsonAsync<List<KataItem>>($"data/katas.json?v={DataVersion}", JsonOptions);
            _katasCache = list ?? new List<KataItem>();
        }
        catch
        {
            _katasCache = new List<KataItem>();
        }
        return _katasCache;
    }

    public Dictionary<string, KataProgress> GetKataStates()
    {
        lock (_lock)
        {
            return _store.KataStates.ToDictionary(
                kv => kv.Key,
                kv => new KataProgress
                {
                    Box = kv.Value.Box,
                    LastCheckedUtc = kv.Value.LastCheckedUtc,
                    Scores = [..kv.Value.Scores],
                    RepeatCount = kv.Value.RepeatCount,
                    LastScoredDay = kv.Value.LastScoredDay,
                    CustomRu = kv.Value.CustomRu,
                    CustomDe = kv.Value.CustomDe,
                    CustomAgeLevel = kv.Value.CustomAgeLevel,
                    CustomBranch = kv.Value.CustomBranch
                });
        }
    }

    public void UpdateKataOverride(string kataId, string ru, string de, string ageLevel, string branch)
    {
        var cleanRu = ru.Trim();
        var cleanDe = de.Trim();
        if (string.IsNullOrWhiteSpace(cleanRu) || string.IsNullOrWhiteSpace(cleanDe)) return;

        lock (_lock)
        {
            if (!_store.KataStates.TryGetValue(kataId, out var st))
            {
                st = new KataProgress();
                _store.KataStates[kataId] = st;
            }
            st.CustomRu = cleanRu;
            st.CustomDe = cleanDe;
            st.CustomAgeLevel = ageLevel.Trim();
            st.CustomBranch = branch.Trim();
        }
        PersistFireAndForget();
    }

    public void SetKataBox(string kataId, int box)
    {
        var clamped = Math.Clamp(box, 0, 5);
        lock (_lock)
        {
            if (!_store.KataStates.TryGetValue(kataId, out var st))
            {
                st = new KataProgress();
                _store.KataStates[kataId] = st;
            }
            st.Box = clamped;
        }
        PersistFireAndForget();
    }

    public void MoveKatasToBox(IEnumerable<string> kataIds, int box)
    {
        var clamped = Math.Clamp(box, 0, 5);
        var changed = false;
        lock (_lock)
        {
            foreach (var id in kataIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!_store.KataStates.TryGetValue(id, out var st))
                {
                    st = new KataProgress();
                    _store.KataStates[id] = st;
                }
                if (st.Box != clamped)
                {
                    st.Box = clamped;
                    changed = true;
                }
            }
        }
        if (changed) PersistFireAndForget();
    }

    public void MarkKataChecked(string kataId)
    {
        lock (_lock)
        {
            if (!_store.KataStates.TryGetValue(kataId, out var st))
            {
                st = new KataProgress();
                _store.KataStates[kataId] = st;
            }
            st.LastCheckedUtc = DateTime.UtcNow;
        }
        PersistFireAndForget();
    }

    /// <summary>
    /// Записывает результат проверки каты: обновляет LastCheckedUtc
    /// и добавляет оценку (0..5) в скользящее окно последних 5 результатов.
    /// </summary>
    public void RecordKataScore(string kataId, int score)
    {
        var clamped = Math.Clamp(score, 0, 5);
        lock (_lock)
        {
            if (!_store.KataStates.TryGetValue(kataId, out var st))
            {
                st = new KataProgress();
                _store.KataStates[kataId] = st;
            }
            st.LastCheckedUtc = DateTime.UtcNow;
            st.RepeatCount = Math.Max(st.RepeatCount, st.Scores.Count) + 1;
            st.Scores.Add(clamped);
            while (st.Scores.Count > 5)
                st.Scores.RemoveAt(0);
        }
        PersistFireAndForget();
    }

    /// <summary>
    /// Возвращает по каждому слову-тегу:
    /// - LearnedCounts: сколько кат с этим тегом в ящиках 4 («Автоматизм») и 5 («Архив»)
    /// - Ratings: средний рейтинг (0..5) по всем оценённым катам с этим тегом
    /// </summary>
    public async Task<(Dictionary<string, int> LearnedCounts, Dictionary<string, double> Ratings)> GetWordStatsFromKatasAsync()
    {
        var katas = await GetKatasAsync();
        var states = GetKataStates();
        var learned = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ratingSums = new Dictionary<string, (double Sum, int Count)>(StringComparer.OrdinalIgnoreCase);

        foreach (var k in katas)
        {
            if (!states.TryGetValue(k.Id, out var st)) continue;

            if (st.Box >= 4)
            {
                foreach (var tag in k.Tags)
                    learned[tag] = learned.TryGetValue(tag, out var c) ? c + 1 : 1;
            }

            if (st.Scores.Count > 0)
            {
                var avg = st.AverageScore;
                foreach (var tag in k.Tags)
                {
                    var cur = ratingSums.TryGetValue(tag, out var acc) ? acc : (0.0, 0);
                    ratingSums[tag] = (cur.Item1 + avg, cur.Item2 + 1);
                }
            }
        }

        var ratings = ratingSums.ToDictionary(
            kv => kv.Key,
            kv => Math.Round(kv.Value.Sum / kv.Value.Count, 1),
            StringComparer.OrdinalIgnoreCase);

        return (learned, ratings);
    }
}
