using System.Collections.Generic;
using System.Threading;

namespace Winhance.Core.Features.Agent;

/// <summary>A model in a model folder.</summary>
/// <param name="Name">As its app shows it: <c>llama3:8b</c>, <c>hf.co/publisher/model:latest</c>, <c>publisher/model</c>. No other
/// model in the folder has the same.</param>
/// <param name="Files">Its files below the model folder, the ones that name the others last. Shared files are listed for
/// every model that uses them.</param>
/// <param name="Problem">Why it is not complete; null when it is.</param>
public sealed record StoredModel(string Name, long Bytes, IReadOnlyList<string> Files, string? Problem);

/// <summary>A folder where an app keeps its models.</summary>
/// <param name="Kind"><c>ollama</c> or <c>lmstudio</c>.</param>
/// <param name="Problem">What could not be read; null when everything was. While there is one, no file counts as unused.</param>
public sealed record ModelStore(string Kind, string Folder, IReadOnlyList<StoredModel> Models, string? Problem);

/// <summary>
/// Makes <c>copy_verified</c> plans: every file is listed with its size and time, so what is approved is exactly what is
/// copied. Making a plan changes nothing. Throws <see cref="System.InvalidOperationException"/> with a sentence for the
/// user when there can be no plan.
/// </summary>
public interface ICopyPlanner
{
    /// <summary>A copy of a folder or file as a new item in <paramref name="destination"/>.</summary>
    /// <param name="principal">Who asks for it; null for the user in the app.</param>
    RepairPlan PlanCopy(string source, string destination, string? principal = null, string? projectId = null, CancellationToken cancellationToken = default);

    /// <summary>The model folders of the apps on this PC that exist now.</summary>
    IReadOnlyList<string> ModelFolders();

    /// <summary>The models in a folder; null when no known app keeps models like that there.</summary>
    ModelStore? ReadModels(string folder);

    /// <summary>A copy of whole models, with what names their parts, into a model folder on another place.</summary>
    /// <param name="models">Names from <see cref="ReadModels"/>.</param>
    RepairPlan PlanModels(string folder, IReadOnlyList<string> models, string destination, string? principal = null, CancellationToken cancellationToken = default);
}
