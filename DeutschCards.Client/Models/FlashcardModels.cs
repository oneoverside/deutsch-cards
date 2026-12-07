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
    public List<string> TelcKnownDeRu { get; set; } = new(); // legacy, см. TelcMarks
    public List<string> TelcKnownRuDe { get; set; } = new(); // legacy, см. TelcMarks
    public Dictionary<string, TelcMark> TelcMarks { get; set; } = new();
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

/// <summary>Карточка telc A1: немецкое слово/выражение и русский перевод.</summary>
public class TelcCard
{
    public string De { get; set; } = string.Empty;
    public string Ru { get; set; } = string.Empty;
    public List<string> Topics { get; set; } = new();
}

/// <summary>Прогресс по слову telc: уверенность 0–3 в каждом направлении + приоритет.</summary>
public class TelcMark
{
    public int DeRu { get; set; }
    public int RuDe { get; set; }
    public bool Priority { get; set; }
}
