using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace JevSharp.Core.Clients;

/// <summary>Maps Microsoft.Extensions.AI decision requests to Jev evaluations and back.</summary>
/// <remarks>
/// Every input is mapped or rejected with <see cref="NotSupportedException"/>; nothing is dropped. Provider-reported values are
/// preserved without clamping or inference, and JevSharp exceptions propagate unchanged.
/// </remarks>
[Experimental("MEAI001")]
internal sealed class JevDecisionClient : IDecisionClient
{
    private const string ConfidenceKey = "confidence";
    private const int MaxChoiceOptions = 255;
    private const int MinScoreLevels = 2;
    private const int MaxScoreLevels = 10;
    private readonly IJevClient client;
    private readonly string? defaultModel;
    private readonly DecisionClientMetadata metadata;

    /// <summary>Wraps a caller-owned JevSharp client.</summary>
    internal JevDecisionClient(IJevClient client, string? defaultModel)
    {
        this.client = client;
        this.defaultModel = defaultModel;
        metadata = new("jevsharp", null, defaultModel, [DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score]);
    }

    /// <inheritdoc />
    public async Task<DecisionResponse> GetDecisionAsync(DecisionRequest request, DecisionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var evaluation = ToJevRequest(request, options);
        var response = await client.EvaluateAsync(evaluation, cancellationToken).ConfigureAwait(false);
        return ToDecisionResponse(request, response);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(DecisionClientMetadata))
        {
            return metadata;
        }

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return serviceType.IsInstanceOfType(client) ? client : null;
    }

    /// <summary>Leaves the caller-owned JevSharp client undisposed.</summary>
    public void Dispose()
    {
    }

    /// <summary>Builds a Jev request, letting a raw <see cref="JevRequest"/> template supply the model and provider options.</summary>
    private JevRequest ToJevRequest(DecisionRequest request, DecisionOptions? options)
    {
        var state = ToState(request);
        var questions = new Dictionary<string, JevQuestion>(StringComparer.Ordinal);
        foreach (var question in request.Questions)
        {
            questions.Add(question.Id, ToJevQuestion(question));
        }

        var template = options?.RawRepresentationFactory?.Invoke(this) as JevRequest;
        return new(state, questions.AsReadOnly())
        {
            Model = template?.Model ?? options?.ModelId ?? defaultModel,
            VercelProviderOptions = template?.VercelProviderOptions
        };
    }

    /// <summary>Maps JSON state or text contents to the single Jev state value.</summary>
    private static JevValue ToState(DecisionRequest request)
    {
        var texts = new List<string>();
        foreach (var content in request.Contents)
        {
            if (content is not TextContent text)
            {
                throw new NotSupportedException(
                    $"JevSharp supports only text decision contents, but the request contains '{content.GetType().Name}'.");
            }

            texts.Add(text.Text);
        }

        if (request.State is JsonElement state)
        {
            if (texts.Count > 0)
            {
                throw new NotSupportedException(
                    "Jev accepts one state value, so text contents cannot be combined with State. Put the text in State, or send the text contents without State.");
            }

            if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
            {
                throw new NotSupportedException($"Jev state must be a JSON string, object, or array, but State is {state.ValueKind}.");
            }

            return JevValue.FromJson(state.GetRawText());
        }

        if (texts.Count > 0)
        {
            return string.Join("\n\n", texts);
        }

        throw new ArgumentException("The decision request must provide state, contents, or both.", nameof(request));
    }

    /// <summary>Maps one decision question to its Jev primitive.</summary>
    private static JevQuestion ToJevQuestion(DecisionQuestion question)
    {
        var instructions = ToText(question.Instructions, question.Id, "instructions");
        if (string.IsNullOrWhiteSpace(instructions))
        {
            throw new NotSupportedException($"Question '{question.Id}' has no instructions, but Jev requires instructions for every question.");
        }

        switch (question)
        {
            case BinaryDecisionQuestion binary:
                var yes = ToOptionalText(binary.TrueDescription, question.Id);
                var no = ToOptionalText(binary.FalseDescription, question.Id);
                return new NoulQuestion(instructions, yes is null && no is null ? null : new NoulCriteria(yes, no));
            case ChoiceDecisionQuestion choice:
                if (choice.Candidates.Count > MaxChoiceOptions)
                {
                    throw new NotSupportedException(
                        $"Choice question '{question.Id}' has {choice.Candidates.Count} candidates, but Jev supports at most {MaxChoiceOptions}.");
                }

                var criteria = new Dictionary<string, JevValue>(StringComparer.Ordinal);
                foreach (var candidate in choice.Candidates)
                {
                    criteria.Add(candidate.Id, ToText(candidate.Description, question.Id, "candidate descriptions"));
                }

                return new ChoiceQuestion(instructions, criteria.AsReadOnly());
            case ScoreDecisionQuestion score:
                if (score.Levels.Count is < MinScoreLevels or > MaxScoreLevels)
                {
                    throw new NotSupportedException(
                        $"Score question '{question.Id}' has {score.Levels.Count} levels, but Jev supports {MinScoreLevels} to {MaxScoreLevels}.");
                }

                var levels = new List<JevValue>(score.Levels.Count);
                foreach (var level in score.Levels)
                {
                    levels.Add(ToText(level.Description, question.Id, "level descriptions"));
                }

                return new ScoreQuestion(instructions, levels.AsReadOnly());
            default:
                throw new NotSupportedException($"Decision questions of type '{question.GetType().Name}' are not supported by JevSharp.");
        }
    }

    /// <summary>Returns a binary outcome description, or null when the question omits it.</summary>
    private static JevValue? ToOptionalText(IList<AIContent>? description, string questionId) =>
        description is not { Count: > 0 } ? (JevValue?)null : ToText(description, questionId, "outcome descriptions");

    /// <summary>Concatenates text items and rejects any other content.</summary>
    private static string ToText(IList<AIContent> contents, string questionId, string part)
    {
        var builder = new StringBuilder();
        foreach (var content in contents)
        {
            if (content is not TextContent text)
            {
                throw new NotSupportedException(
                    $"Question '{questionId}' uses '{content.GetType().Name}' in its {part}, but Jev supports only text there.");
            }

            builder.Append(text.Text);
        }

        return builder.ToString();
    }

    /// <summary>Maps Jev answers back to decision answers in request order.</summary>
    private static DecisionResponse ToDecisionResponse(DecisionRequest request, JevResponse response)
    {
        var answers = new List<DecisionAnswer>(request.Questions.Count);
        foreach (var question in request.Questions)
        {
            if (response.Answers is null || !response.Answers.TryGetValue(question.Id, out var native) || native is null)
            {
                answers.Add(new UnansweredDecisionAnswer(question.Id, question.Kind));
                continue;
            }

            DecisionAnswer answer;
            try
            {
                answer = (question, native) switch
                {
                    (BinaryDecisionQuestion, NoulAnswer noul) => new BinaryDecisionAnswer(question.Id, noul.Probability),
                    (ChoiceDecisionQuestion, ChoiceAnswer choice) => new ChoiceDecisionAnswer(question.Id, choice.Choice,
                        ToChoiceProbabilities(choice.Probabilities))
                    {
                        AdditionalProperties = ToConfidence(choice.Confidence)
                    },
                    (ScoreDecisionQuestion score, ScoreAnswer value) => new ScoreDecisionAnswer(question.Id, value.Score,
                        ToScoreProbabilities(score, value.Probabilities))
                    {
                        AdditionalProperties = ToConfidence(value.Confidence)
                    },
                    _ => throw new InvalidOperationException($"The {native.GetType().Name} does not match a {question.Kind} question.")
                };
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new InvalidOperationException($"The Jev answer for question '{question.Id}' is invalid: {ex.Message}", ex);
            }

            answer.RawRepresentation = native;
            answers.Add(answer);
        }

        return new(answers)
        {
            ModelId = response.Model,
            Usage = response.Usage is { } usage
                ? new() { InputTokenCount = usage.InputTokens, OutputTokenCount = usage.OutputTokens }
                : null,
            RawRepresentation = response
        };
    }

    /// <summary>Copies choice probabilities, which Jev keys by candidate ID.</summary>
    private static List<DecisionProbability> ToChoiceProbabilities(IReadOnlyDictionary<string, double>? probabilities)
    {
        var result = new List<DecisionProbability>();
        if (probabilities is not null)
        {
            foreach (var (id, value) in probabilities)
            {
                result.Add(new(id, value));
            }
        }

        return result;
    }

    /// <summary>Maps score probabilities from Jev level positions ("0", "1", ...) to level IDs.</summary>
    private static List<DecisionProbability> ToScoreProbabilities(ScoreDecisionQuestion question,
        IReadOnlyDictionary<string, double>? probabilities)
    {
        var result = new List<DecisionProbability>();
        if (probabilities is not null)
        {
            foreach (var (key, value) in probabilities)
            {
                if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var position) || position >= question.Levels.Count)
                {
                    throw new InvalidOperationException($"Level position '{key}' is outside the question's {question.Levels.Count} levels.");
                }

                result.Add(new(question.Levels[position].Id, value));
            }
        }

        return result;
    }

    /// <summary>Reports Jev confidence, when present, as an additional answer property.</summary>
    private static AdditionalPropertiesDictionary? ToConfidence(double? confidence) =>
        confidence is { } value ? new() { [ConfidenceKey] = value } : null;
}
