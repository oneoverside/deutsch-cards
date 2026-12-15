using System.Text.Json;

namespace DeutschCards.Client.Models;

/// <summary>Полный пробный экзамен telc Deutsch A1 (Übungstest 1): задания, аудио, ключи.</summary>
public class MockExamData
{
    public MockExamInfo? Info { get; set; }
    public List<MockItem> Hoeren { get; set; } = new();
    public List<MockItem> Lesen { get; set; } = new();
    public MockWrite1? SchreibenTeil1 { get; set; }
    public MockWrite2? SchreibenTeil2 { get; set; }
    public MockSpeak1? SprechenTeil1 { get; set; }
    public MockSpeakCards? SprechenTeil2 { get; set; }
    public MockSpeakCards? SprechenTeil3 { get; set; }
}

public class MockExamInfo
{
    public string Title { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public int TotalPoints { get; set; }
    public int PassPoints { get; set; }
    public MockSchriftlich? Schriftlich { get; set; }
    public int Muendlich { get; set; }
    public List<MockGrade> Grades { get; set; } = new();
}

public class MockSchriftlich
{
    public int Hoeren { get; set; }
    public int Lesen { get; set; }
    public int Schreiben { get; set; }
}

public class MockGrade
{
    public int Min { get; set; }
    public string Label { get; set; } = string.Empty;
}

public class MockItem
{
    public string Id { get; set; } = string.Empty;
    public int Teil { get; set; }
    public string Frage { get; set; } = string.Empty;
    public List<string>? Options { get; set; }
    public JsonElement Answer { get; set; }
    public string? Text { get; set; }
    public string? Audio { get; set; }
    public string? Transcript { get; set; }

    public bool IsBoolAnswer => Answer.ValueKind is JsonValueKind.True or JsonValueKind.False;
    public bool BoolAnswer => IsBoolAnswer && Answer.GetBoolean();
    public string ChoiceAnswer => !IsBoolAnswer && Answer.ValueKind == JsonValueKind.String ? Answer.GetString() ?? string.Empty : string.Empty;
}

public class MockWrite1
{
    public string Anweisung { get; set; } = string.Empty;
    public List<MockField> Felder { get; set; } = new();
}

public class MockField
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<string> Antworten { get; set; } = new();
}

public class MockWrite2
{
    public string Anweisung { get; set; } = string.Empty;
    public List<MockCriterion> Bewertung { get; set; } = new();
}

public class MockCriterion
{
    public string Label { get; set; } = string.Empty;
    public double Max { get; set; }
    public List<MockCriterionOption> Optionen { get; set; } = new();
}

public class MockCriterionOption
{
    public double Punkte { get; set; }
    public string Text { get; set; } = string.Empty;
}

public class MockSpeak1
{
    public string Titel { get; set; } = string.Empty;
    public List<string> Aufgaben { get; set; } = new();
    public string Hinweis { get; set; } = string.Empty;
}

public class MockSpeakCards
{
    public string Titel { get; set; } = string.Empty;
    public string Anweisung { get; set; } = string.Empty;
    public List<MockSpeakCard> Karten { get; set; } = new();
}

public class MockSpeakCard
{
    public string? Thema { get; set; }
    public List<string>? Woerter { get; set; }
    public string? Bild { get; set; }
    public string? Wort { get; set; }
}
