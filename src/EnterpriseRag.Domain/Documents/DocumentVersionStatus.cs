namespace EnterpriseRag.Domain.Documents;

public enum DocumentVersionStatus
{
    Pending = 0,
    Uploading = 1,
    Uploaded = 2,
    Processing = 3,
    Indexed = 4,
    Failed = 5,
    Deleting = 6,
    Deleted = 7,
}
