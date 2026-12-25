namespace EnterpriseRag.Domain.Indexing;

public enum IndexConfigurationStatus
{
    /// <summary>Being (re)built next to the active one; not queryable yet.</summary>
    Building = 0,

    /// <summary>The configuration queries and new ingestion use. At most one exists.</summary>
    Active = 1,

    /// <summary>Superseded or abandoned; its vector collection is deleted.</summary>
    Retired = 2,
}
