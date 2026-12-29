namespace MyHub.VideoHosting.API.DTOs
{
    /// <summary>Create a collection (course). Description is optional.</summary>
    public class CreateCollectionRequest
    {
        public string Name { get; set; }
        public string Description { get; set; }
    }

    /// <summary>Rename / re-describe a collection.</summary>
    public class RenameCollectionRequest
    {
        public string Name { get; set; }
        public string Description { get; set; }
    }
}
