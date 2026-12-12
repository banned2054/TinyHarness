using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;

namespace TinyHarness.Core.Services.ChatCompletions.Configuration;

/// <summary>
///     <para>从可信用户目录定位模型，保留目录中的供应商与模型对象。</para>
///     <para>Locates a model in the trusted user catalog and returns its provider and model entries.</para>
/// </summary>
internal static class ModelCatalogLookup
{
    /// <summary>
    ///     <para>按供应商名与模型 ID 查找；任一项缺失时返回 null。</para>
    ///     <para>Looks up a provider name and model ID, returning null if either entry is missing.</para>
    /// </summary>
    internal static (UserProfile Profile, UserProfileModel Model)? FindByName(
        IReadOnlyList<UserProfile> profiles, string? profileName, string? modelId)
    {
        var profile = profiles.SingleOrDefault(item => item.Name == profileName);
        var model   = profile?.Models.SingleOrDefault(item => item.Id == modelId);
        return profile is not null && model is not null ? (profile, model) : null;
    }

    /// <summary>
    ///     <para>没有供应商提示时，仅返回模型 ID、端点和协议均匹配的唯一目录项。</para>
    ///     <para>Without a provider hint, returns only a unique match on model ID, endpoint and protocol.</para>
    /// </summary>
    internal static (UserProfile Profile, UserProfileModel Model)? FindUniqueByIdentity(
        IReadOnlyList<UserProfile> profiles, SessionModelIdentity identity)
    {
        var matches = profiles.SelectMany(profile => profile.Models.Select(model => (Profile : profile, Model : model)))
                              .Where(item => item.Model.Id         == identity.ModelId  &&
                                             item.Profile.Endpoint == identity.Endpoint &&
                                             item.Profile.ChatApi  == identity.ChatApi).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
