namespace EzForensics.Core.Cloud;

/// <summary>Finds the resource an activity log or a check talks about.</summary>
public interface ICloudLinker
{
    /// <summary><see cref="CloudResource.Id"/>, or null. <paramref name="type"/> is needed for plain names; without it only ARNs and unique IDs match.</summary>
    string? Find(string value, string? type, string account, string region);
}
