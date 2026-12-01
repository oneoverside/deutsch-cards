using System.Text.Json;
using Изучение_языка.Models;

namespace Изучение_языка.Services;

public class FlashcardService
{
    private readonly string _filePath;
    private readonly string _lidFilePath;
    private readonly Lock _lock = new();
    private FlashcardDataStore _store = new();
    private List<LidQuestion> _lidQuestions = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public FlashcardService(IWebHostEnvironment env)
    {
        var dataDir = Path.Combine(env.ContentRootPath, "Data");
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, "flashcards.json");
        _lidFilePath = Path.Combine(dataDir, "lid_questions.json");
        LoadLidQuestions();
        LoadOrSeed();
    }

    private void LoadLidQuestions()
    {
        lock (_lock)
        {
            if (!File.Exists(_lidFilePath)) return;
            try
            {
                var json = File.ReadAllText(_lidFilePath);
                var loaded = JsonSerializer.Deserialize<List<LidQuestion>>(json, JsonOptions);
                if (loaded != null)
                {
                    // Оставляем только общие вопросы (без дефиса) и вопросы Hessen (HE-*), всё в одной куче
                    var filtered = loaded
                        .Where(q => !q.Num.Contains('-') || q.Num.StartsWith("HE-", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    _lidQuestions = filtered;

                    if (filtered.Count != loaded.Count)
                    {
                        SaveLidQuestions();
                    }
                }
            }
            catch
            {
                _lidQuestions = new();
            }
        }
    }

    private void SaveLidQuestions()
    {
        var json = JsonSerializer.Serialize(_lidQuestions, JsonOptions);
        File.WriteAllText(_lidFilePath, json);
    }

    private void LoadOrSeed()
    {
        lock (_lock)
        {
            if (File.Exists(_filePath))
            {
                try
                {
                    var json = File.ReadAllText(_filePath);
                    var loaded = JsonSerializer.Deserialize<FlashcardDataStore>(json);
                    if (loaded != null)
                    {
                        _store = loaded;
                        return;
                    }
                }
                catch
                {
                    // Если файл поврежден, инициализируем заново
                }
            }

            SeedDefaultData();
            Save();
        }
    }

    private void SeedDefaultData()
    {
        var listA1 = new FlashcardList { Name = "A1", Description = "Базовый уровень немецкого" };
        var listA2 = new FlashcardList { Name = "A2", Description = "Элементарный уровень" };
        var listIt = new FlashcardList { Name = "Комп. терминология", Description = "IT и компьютерные термины" };

        _store.Lists = [listA1, listA2, listIt];

        _store.Cards =
        [
            new Flashcard
            {
                Front = "der Computer",
                Back = "компьютер",
                ListIds = [listA1.Id, listIt.Id]
            },
            new Flashcard
            {
                Front = "die Tastatur",
                Back = "клавиатура",
                ListIds = [listA2.Id, listIt.Id]
            },
            new Flashcard
            {
                Front = "das Passwort",
                Back = "пароль",
                ListIds = [listA1.Id, listIt.Id]
            },
            new Flashcard
            {
                Front = "speichern",
                Back = "сохранять",
                ListIds = [listA2.Id, listIt.Id]
            },
            new Flashcard
            {
                Front = "herunterladen",
                Back = "скачивать (загружать)",
                ListIds = [listA2.Id, listIt.Id]
            },
            new Flashcard
            {
                Front = "Guten Morgen",
                Back = "Доброе утро",
                ListIds = [listA1.Id]
            },
            new Flashcard
            {
                Front = "sprechen",
                Back = "говорить, разговаривать",
                ListIds = [listA1.Id]
            },
            new Flashcard
            {
                Front = "verstehen",
                Back = "понимать",
                ListIds = [listA1.Id]
            },
            new Flashcard
            {
                Front = "die Erfahrung",
                Back = "опыт",
                ListIds = [listA2.Id]
            },
            new Flashcard
            {
                Front = "entwickeln",
                Back = "разрабатывать, развивать",
                ListIds = [listA2.Id, listIt.Id]
            },
            new Flashcard
            {
                Front = "das Netzwerk",
                Back = "сеть",
                ListIds = [listIt.Id]
            }
        ];

        if (_lidQuestions.Count > 0)
        {
            ImportLidAsFlashcardsInternal();
        }
    }

    private void Save()
    {
        var json = JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_filePath, json);
    }

    public List<LidQuestion> GetAllLidQuestions()
    {
        lock (_lock)
        {
            return _lidQuestions.Select(CloneLidQuestion).ToList();
        }
    }

    public List<LidQuestion> GetActiveLidQuestions()
    {
        lock (_lock)
        {
            return _lidQuestions.Where(q => !q.IsHidden).Select(CloneLidQuestion).ToList();
        }
    }

    public List<LidQuestion> GetRandomLidQuestions(int count, bool includeHidden = false)
    {
        lock (_lock)
        {
            var pool = includeHidden
                ? _lidQuestions
                : _lidQuestions.Where(q => !q.IsHidden).ToList();

            if (pool.Count == 0) return new();

            return pool
                .OrderBy(_ => Random.Shared.Next())
                .Take(Math.Clamp(count, 1, pool.Count))
                .Select(CloneLidQuestion)
                .ToList();
        }
    }

    public void SetLidQuestionHidden(string num, bool isHidden)
    {
        lock (_lock)
        {
            var q = _lidQuestions.FirstOrDefault(x => x.Num.Equals(num, StringComparison.OrdinalIgnoreCase));
            if (q == null) return;
            q.IsHidden = isHidden;
            SaveLidQuestions();
        }
    }

    public void SetAllLidQuestionsHidden(bool isHidden)
    {
        lock (_lock)
        {
            foreach (var q in _lidQuestions)
            {
                q.IsHidden = isHidden;
            }
            SaveLidQuestions();
        }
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

            SaveLidQuestions();
        }
    }

    private static LidQuestion CloneLidQuestion(LidQuestion q) => new()
    {
        Num = q.Num,
        Question = q.Question,
        A = q.A,
        B = q.B,
        C = q.C,
        D = q.D,
        Solution = q.Solution,
        Category = q.Category,
        Image = q.Image,
        Context = q.Context,
        IsHidden = q.IsHidden,
        Ru = q.Ru == null
            ? new LidTranslation()
            : new LidTranslation
            {
                Question = q.Ru.Question,
                A = q.Ru.A,
                B = q.Ru.B,
                C = q.Ru.C,
                D = q.Ru.D,
                Context = q.Ru.Context
            }
    };

    public int ImportLidAsFlashcards()
    {
        lock (_lock)
        {
            var added = ImportLidAsFlashcardsInternal();
            if (added > 0)
            {
                Save();
            }
            return added;
        }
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
                if (!existing.ListIds.Contains(targetList.Id))
                {
                    existing.ListIds.Add(targetList.Id);
                    addedCount++;
                }
                continue;
            }

            var correctDe = q.GetCorrectAnswerText();
            var correctRu = q.GetCorrectAnswerRuText();
            var questionRu = q.Ru?.Question ?? string.Empty;

            var backParts = new List<string> { $"✓ {correctDe}" };
            if (!string.IsNullOrWhiteSpace(correctRu))
            {
                backParts.Add($"({correctRu})");
            }
            if (!string.IsNullOrWhiteSpace(questionRu))
            {
                backParts.Add($"Вопрос: {questionRu}");
            }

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
        lock (_lock)
        {
            return _store.Lists
                .Select(l => new FlashcardList { Id = l.Id, Name = l.Name, Description = l.Description })
                .ToList();
        }
    }

    public List<Flashcard> GetCards()
    {
        lock (_lock)
        {
            return _store.Cards
                .OrderByDescending(c => c.CreatedAt)
                .Select(c => new Flashcard
                {
                    Id = c.Id,
                    Front = c.Front,
                    Back = c.Back,
                    ListIds = [..c.ListIds],
                    CreatedAt = c.CreatedAt
                })
                .ToList();
        }
    }

    public FlashcardList AddList(string name, string description = "")
    {
        lock (_lock)
        {
            var newList = new FlashcardList
            {
                Name = name.Trim(),
                Description = description.Trim()
            };
            _store.Lists.Add(newList);
            Save();
            return newList;
        }
    }

    public void DeleteList(Guid listId)
    {
        lock (_lock)
        {
            _store.Lists.RemoveAll(l => l.Id == listId);
            foreach (var card in _store.Cards)
            {
                card.ListIds.Remove(listId);
            }
            Save();
        }
    }

    public Flashcard AddCard(string front, string back, IEnumerable<Guid> listIds)
    {
        lock (_lock)
        {
            var card = new Flashcard
            {
                Front = front.Trim(),
                Back = back.Trim(),
                ListIds = listIds.Distinct().ToList(),
                CreatedAt = DateTime.UtcNow
            };
            _store.Cards.Add(card);
            Save();
            return card;
        }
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
            Save();
        }
    }

    public void DeleteCard(Guid cardId)
    {
        lock (_lock)
        {
            _store.Cards.RemoveAll(c => c.Id == cardId);
            Save();
        }
    }

    public List<Flashcard> GetRandomCards(IEnumerable<Guid>? filterListIds, int count)
    {
        lock (_lock)
        {
            var filterSet = filterListIds?.ToHashSet();
            IEnumerable<Flashcard> query = _store.Cards;

            if (filterSet != null && filterSet.Count > 0)
            {
                query = query.Where(c => c.ListIds.Any(id => filterSet.Contains(id)));
            }

            var filtered = query.ToList();
            var takeCount = Math.Clamp(count, 1, Math.Max(1, filtered.Count));

            return filtered
                .OrderBy(_ => Random.Shared.Next())
                .Take(takeCount)
                .Select(c => new Flashcard
                {
                    Id = c.Id,
                    Front = c.Front,
                    Back = c.Back,
                    ListIds = [..c.ListIds],
                    CreatedAt = c.CreatedAt
                })
                .ToList();
        }
    }
}
