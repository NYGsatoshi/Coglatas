using System.Collections;

namespace Coglatas.Domain.Entities;

public enum SurveyBranchDestinationKind { Question, Section, Complete }

public sealed record SurveyBranchDestination
{
    private SurveyBranchDestination(SurveyBranchDestinationKind kind, string? key)
    {
        Kind = kind;
        Key = key;
    }

    public SurveyBranchDestinationKind Kind { get; }
    public string? Key { get; }
    public static SurveyBranchDestination Complete { get; } = new(SurveyBranchDestinationKind.Complete, null);

    public static SurveyBranchDestination Question(string fieldKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldKey);
        return new SurveyBranchDestination(SurveyBranchDestinationKind.Question, fieldKey);
    }

    public static SurveyBranchDestination Section(string sectionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionKey);
        return new SurveyBranchDestination(SurveyBranchDestinationKind.Section, sectionKey);
    }
}

public sealed record SurveyBranchTransition(SurveyBranchCondition Condition, SurveyBranchDestination Destination);

public sealed record SurveyBranchLayoutQuestion(
    string FieldKey, string? SectionKey, IReadOnlyList<SurveyBranchTransition> Transitions,
    SurveyBranchDestination? Fallback = null);

/// <summary>Validates the structure of one proposed effective question order before publication.</summary>
public static class SurveyBranchLayout
{
    public static void Validate(IReadOnlyList<SurveyBranchLayoutQuestion> questions) => ResolveDestinations(questions);

    internal static IReadOnlyDictionary<SurveyBranchDestination, int> ResolveDestinations(
        IReadOnlyList<SurveyBranchLayoutQuestion> questions)
    {
        ArgumentNullException.ThrowIfNull(questions);
        if (questions.Count == 0)
        {
            throw new ArgumentException("A branch layout must contain an entry question.", nameof(questions));
        }

        var fieldOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var sectionEntries = new Dictionary<string, int>(StringComparer.Ordinal);
        var destinations = new Dictionary<SurveyBranchDestination, int>();
        string? previousSection = null;
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index];
            ArgumentNullException.ThrowIfNull(question);
            ArgumentException.ThrowIfNullOrWhiteSpace(question.FieldKey);
            ArgumentNullException.ThrowIfNull(question.Transitions);
            if (!fieldOrder.TryAdd(question.FieldKey, index))
            {
                throw new ArgumentException($"Question '{question.FieldKey}' occurs twice in the branch layout.", nameof(questions));
            }

            if (question.SectionKey is { } section)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(section);
                if (section != previousSection && !sectionEntries.TryAdd(section, index))
                {
                    throw new ArgumentException($"Section '{section}' is split across the branch layout.", nameof(questions));
                }
            }

            previousSection = question.SectionKey;
        }

        // Forward edges let us intersect predecessor histories before examining a source.
        // Every condition may be true here; predicate satisfiability is a separate check.
        var reachedOnEveryPath = new BitArray?[questions.Count];
        reachedOnEveryPath[0] = new BitArray(questions.Count);
        for (var source = 0; source < questions.Count; source++)
        {
            var question = questions[source];
            var guaranteed = reachedOnEveryPath[source] ??
                throw new ArgumentException($"Question '{question.FieldKey}' is unreachable.", nameof(questions));
            guaranteed[source] = true;

            foreach (var transition in question.Transitions)
            {
                ArgumentNullException.ThrowIfNull(transition);
                ArgumentNullException.ThrowIfNull(transition.Condition);
                ArgumentNullException.ThrowIfNull(transition.Destination);
                foreach (var dependency in transition.Condition.Dependencies)
                {
                    if (!fieldOrder.TryGetValue(dependency, out var dependencyIndex) || !guaranteed[dependencyIndex])
                    {
                        throw new ArgumentException(
                            $"Question '{dependency}' is not reached on every path to '{question.FieldKey}'.", nameof(questions));
                    }
                }

                AddEdge(Resolve(transition.Destination), source, guaranteed);
            }

            AddEdge(question.Fallback is { } fallback ? Resolve(fallback) : source + 1, source, guaranteed);
        }

        return destinations;

        int Resolve(SurveyBranchDestination destination)
        {
            if (destinations.TryGetValue(destination, out var target))
            {
                return target;
            }

            if (destination.Kind == SurveyBranchDestinationKind.Complete)
            {
                target = questions.Count;
            }
            else
            {
                var positions = destination.Kind == SurveyBranchDestinationKind.Question ? fieldOrder : sectionEntries;
                if (!positions.TryGetValue(destination.Key!, out target))
                {
                    throw new ArgumentException($"The branch destination '{destination.Key}' does not exist.", nameof(questions));
                }
            }

            destinations.Add(destination, target);
            return target;
        }

        void AddEdge(int target, int source, BitArray guaranteed)
        {
            if (target <= source)
            {
                throw new ArgumentException(
                    $"The transition from '{questions[source].FieldKey}' to '{questions[target].FieldKey}' must go forward.",
                    nameof(questions));
            }

            if (target < questions.Count)
            {
                if (reachedOnEveryPath[target] is { } known)
                {
                    known.And(guaranteed);
                }
                else
                {
                    reachedOnEveryPath[target] = new BitArray(guaranteed);
                }
            }
        }
    }
}
