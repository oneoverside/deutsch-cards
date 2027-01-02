namespace DeutschCards.Client.Models;

public class FlashcardList
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public class Flashcard
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Front { get; set; } = string.Empty; // Немецкий (или сторона 1)
    public string Back { get; set; } = string.Empty;  // Перевод (или сторона 2)
    public List<Guid> ListIds { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class FlashcardDataStore
{
    public List<FlashcardList> Lists { get; set; } = new();
    public List<Flashcard> Cards { get; set; } = new();
    public List<StudySession> Sessions { get; set; } = new();
    public Dictionary<string, TelcMark> TelcMarks { get; set; } = new();
    public TelcTiming TelcTiming { get; set; } = new();
    public List<TelcCard> SentenceCards { get; set; } = new();
    public Dictionary<string, KataProgress> KataStates { get; set; } = new();
}

/// <summary>Незаконченное повторение: карточки или LiD-тест. По завершении удаляется.</summary>
public class StudySession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = "cards"; // "cards" | "lid"
    public string Title { get; set; } = string.Empty;
    public List<string> ItemKeys { get; set; } = new(); // card Id либо LiD Num, в порядке показа
    public int CurrentIndex { get; set; }
    public Dictionary<string, string> Answers { get; set; } = new(); // lid: позиция -> вариант
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class LidQuestion
{
    public string Num { get; set; } = string.Empty;
    public string Question { get; set; } = string.Empty;
    public string A { get; set; } = string.Empty;
    public string B { get; set; } = string.Empty;
    public string C { get; set; } = string.Empty;
    public string D { get; set; } = string.Empty;
    public string Solution { get; set; } = "a"; // "a", "b", "c", "d"
    public string Category { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string Context { get; set; } = string.Empty;
    public bool IsHidden { get; set; } // Если true (выучено / галочка поставлена) — не показывать в тренировке
    public LidTranslation? Ru { get; set; }

    public string GetCorrectAnswerText() => Solution.ToLowerInvariant() switch
    {
        "a" => A,
        "b" => B,
        "c" => C,
        "d" => D,
        _ => string.Empty
    };

    public string GetCorrectAnswerRuText() => Solution.ToLowerInvariant() switch
    {
        "a" => Ru?.A ?? string.Empty,
        "b" => Ru?.B ?? string.Empty,
        "c" => Ru?.C ?? string.Empty,
        "d" => Ru?.D ?? string.Empty,
        _ => string.Empty
    };
}

public class LidTranslation
{
    public string Question { get; set; } = string.Empty;
    public string A { get; set; } = string.Empty;
    public string B { get; set; } = string.Empty;
    public string C { get; set; } = string.Empty;
    public string D { get; set; } = string.Empty;
    public string Context { get; set; } = string.Empty;
}

/// <summary>Пороги времени ответа для предложений (секунды, настраиваются в UI).</summary>
public class TelcTiming
{
    public double ConfBase { get; set; } = 0.5;
    public double UnsureBase { get; set; } = 2.0;
    public double PerRu { get; set; } = 0.2;
    public double PerDe { get; set; } = 0.2;
}

/// <summary>Карточка telc A1: немецкое слово/выражение и русский перевод.</summary>
public class TelcCard
{
    public string De { get; set; } = string.Empty;
    public string Ru { get; set; } = string.Empty;
    public List<string> Topics { get; set; } = new();
    /// <summary>Возрастная шкала носителя: "4 года", "5 лет", "6 лет", "6+" (опционально).</summary>
    public string AgeLevel { get; set; } = string.Empty;
}

/// <summary>Слово из базового словаря (глаголы, служебные, существительные, прилагательные).</summary>
public class BaseWordEntry
{
    public int Rank { get; set; }
    public string Word { get; set; } = string.Empty;
    public string Article { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Ru { get; set; } = string.Empty;
    public string Chance { get; set; } = string.Empty;
    public int LearnedKatas { get; set; }
    public double Rating { get; set; }
}

/// <summary>Ката-предложение (статическая база katas.json).</summary>
public class KataItem
{
    public string Id { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string AgeLevel { get; set; } = string.Empty;
    public string Ru { get; set; } = string.Empty;
    public string De { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
}

/// <summary>Прогресс пользователя по одной кате: ящик (0..5), дата проверки, последние до 5 оценок (1..5).</summary>
public class KataProgress
{
    /// <summary>0=Новые, 1=Тренирую, 2=Подучил, 3=Хорошо знаю, 4=Автоматизм, 5=Архив.</summary>
    public int Box { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    /// <summary>Последние до 5 оценок (0..5), старые вытесняются новыми.</summary>
    public List<int> Scores { get; set; } = new();
    /// <summary>Сколько всего раз ката была пройдена/оценена.</summary>
    public int RepeatCount { get; set; }
    /// <summary>Учебные сутки последней учтённой оценки (yyyy-MM-dd, сброс в 12:00 дня).</summary>
    public string LastScoredDay { get; set; } = string.Empty;
    /// <summary>Пользовательские правки текста/метаданных каты (если пусто — берётся оригинал из katas.json).</summary>
    public string? CustomRu { get; set; }
    public string? CustomDe { get; set; }
    public string? CustomAgeLevel { get; set; }
    public string? CustomBranch { get; set; }

    public double AverageScore => Scores.Count == 0 ? 0.0 : Scores.Average();
}

/// <summary>FSRS-состояние памяти по одному направлению карточки telc.</summary>
public class FsrsState
{
    public double D { get; set; } // сложность 1..10
    public double S { get; set; } // стабильность в днях (R падает до 90% за S дней)
    public DateTime LastUtc { get; set; } // момент последнего повторения
    public int LastGrade { get; set; } // 0 = ещё не повторяли, 1..4 = Again/Hard/Good/Easy
    public bool IsNew => LastGrade == 0;
}

/// <summary>Прогресс по слову telc: FSRS-память в каждом направлении + приоритет.</summary>
public class TelcMark
{
    public FsrsState De { get; set; } = new();
    public FsrsState Ru { get; set; } = new();
    public bool Priority { get; set; }
}

/// <summary>
/// Упрощённый FSRS-4.5: модель памяти Difficulty–Stability–Retrievability
/// с дефолтными параметрами open-spaced-repetition (desired retention 90%).
/// Формулы: https://github.com/open-spaced-repetition/awesome-fsrs/wiki/The-Algorithm
/// </summary>
public static class Fsrs
{
    public const double DesiredRetention = 0.9;
    public const double Decay = -0.5;
    public const double Factor = 19.0 / 81.0;
    public const double MaxIntervalDays = 365.0;
    public const double MinStability = 0.01;
    public const double MatureStabilityDays = 21.0; // S >= 21 дня = «зрелое» слово

    // Дефолтные параметры FSRS-4.5 (17 штук).
    public static readonly double[] W =
    [
        0.4872, 1.4003, 3.7145, 13.8206, 5.1618, 1.2298, 0.8975, 0.031,
        1.6474, 0.1367, 1.0461, 2.1072, 0.0793, 0.3246, 1.587, 0.2272, 2.8755
    ];

    /// <summary>Вероятность вспомнить через elapsedDays дней (0..1).</summary>
    public static double Retrievability(double s, double elapsedDays) =>
        Math.Pow(1 + Factor * Math.Max(0, elapsedDays) / Math.Max(s, MinStability), Decay);

    /// <summary>Интервал в днях, через который R упадёт до requestedRetention.</summary>
    public static double NextInterval(double s, double requestedRetention = DesiredRetention)
    {
        var raw = s / Factor * (Math.Pow(requestedRetention, 1 / Decay) - 1);
        return Math.Clamp(raw, MinStability, MaxIntervalDays);
    }

    public static double InitStability(int g) => W[Math.Clamp(g, 1, 4) - 1];

    public static double InitDifficulty(int g) =>
        Math.Clamp(W[4] - (Math.Clamp(g, 1, 4) - 3) * W[5], 1, 10);

    /// <summary>Новое D после ответа (mean reversion к D0(3), защита от ease hell).</summary>
    public static double UpdateDifficulty(double d, int g)
    {
        g = Math.Clamp(g, 1, 4);
        var next = W[7] * W[4] + (1 - W[7]) * (d - W[6] * (g - 3));
        return Math.Clamp(next, 1, 10);
    }

    /// <summary>Новая S после успешного вспоминания (Hard/Good/Easy).</summary>
    public static double UpdateRecallStability(double s, double d, double r, int g)
    {
        g = Math.Clamp(g, 2, 4);
        var hardPenalty = g == 2 ? W[15] : 1.0;
        var easyBonus = g == 4 ? W[16] : 1.0;
        var inc = Math.Exp(W[8]) * (11 - d) * Math.Pow(s, -W[9])
            * (Math.Exp(W[10] * (1 - r)) - 1) * hardPenalty * easyBonus;
        return Math.Max(MinStability, s * (1 + Math.Max(0, inc)));
    }

    /// <summary>Новая S после провала (Again). Никогда не выше старой.</summary>
    public static double UpdateForgetStability(double s, double d, double r)
    {
        var f = W[11] * Math.Pow(d, -W[12]) * (Math.Pow(s + 1, W[13]) - 1) * Math.Exp(W[14] * (1 - r));
        return Math.Max(MinStability, Math.Min(s, f));
    }

    /// <summary>Дата следующего повтора: LastUtc + интервал (при retention 90% это LastUtc + S).</summary>
    public static DateTime DueUtc(DateTime lastUtc, double s) =>
        lastUtc == default ? DateTime.MinValue : lastUtc.AddDays(NextInterval(s));
}
