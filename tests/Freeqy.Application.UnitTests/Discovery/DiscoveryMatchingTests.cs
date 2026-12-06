using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Discovery;
using Freeqy.Application.Features.Openings;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Users;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Application.UnitTests.Discovery;

public class DiscoveryMatchingTests
{
    private static readonly IServiceProvider Services = new ServiceCollection()
        .AddSingleton(TimeProvider.System)
        .AddApplication()
        .BuildServiceProvider();

    private static FluentValidation.Results.ValidationResult Validate<T>(T message) =>
        Services.GetRequiredService<IValidator<T>>().Validate(message);

    // ---------- Full-Text query builder ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!! --- \"\"\" ***")]
    public void Full_text_query_returns_null_when_no_searchable_tokens(string? input)
    {
        FullTextQuery.Tokenize(input).ShouldBeEmpty();
        FullTextQuery.BuildContainsCondition(input).ShouldBeNull();
    }

    [Fact]
    public void Full_text_query_builds_safe_prefix_and_condition_for_english_and_arabic()
    {
        FullTextQuery.BuildContainsCondition("Smart Campus 2026")
            .ShouldBe("\"Smart*\" AND \"Campus*\" AND \"2026*\"");

        FullTextQuery.BuildContainsCondition("مشروع تخرج ذكاء اصطناعي")
            .ShouldBe("\"مشروع*\" AND \"تخرج*\" AND \"ذكاء*\" AND \"اصطناعي*\"");
    }

    [Fact]
    public void Full_text_query_strips_injection_and_quotes_reserved_operators()
    {
        FullTextQuery.BuildContainsCondition("\"flutter\" OR 1=1; -- NEAR NOT")
            .ShouldBe("\"flutter*\" AND \"OR*\" AND \"1*\" AND \"NEAR*\" AND \"NOT*\"");
    }

    [Fact]
    public void Full_text_query_deduplicates_and_caps_tokens()
    {
        var input = "one ONE two three four five six seven eight nine ten eleven twelve";
        var tokens = FullTextQuery.Tokenize(input);

        tokens.Count.ShouldBe(FullTextQuery.MaxTokens);
        tokens[0].ShouldBe("one");
        tokens[^1].ShouldBe("ten");
    }

    [Fact]
    public void Escape_like_escapes_sql_wildcards()
    {
        FullTextQuery.EscapeLike(@" 50%_off [test]\path ")
            .ShouldBe(@"50\%\_off \[test]\\path");
    }

    // ---------- Matching scores ----------

    [Fact]
    public void Opening_score_is_zero_without_matches_and_rewards_count_and_coverage()
    {
        MatchingScore.ForOpening(0, 3, true, true).ShouldBe(0);
        MatchingScore.ForOpening(2, 0, true, true).ShouldBe(0);

        var fullCoverage = MatchingScore.ForOpening(2, 2, false, false);     // 40 + 30 = 70
        var partialCoverage = MatchingScore.ForOpening(2, 5, false, false);  // 40 + 12 = 52
        var singleMatch = MatchingScore.ForOpening(1, 2, false, false);      // 20 + 15 = 35

        fullCoverage.ShouldBe(70);
        partialCoverage.ShouldBe(52);
        singleMatch.ShouldBe(35);
        fullCoverage.ShouldBeGreaterThan(partialCoverage);
        partialCoverage.ShouldBeGreaterThan(singleMatch);
    }

    [Fact]
    public void Campus_bonus_adds_university_and_requires_same_university_for_faculty()
    {
        var baseScore = MatchingScore.ForOpening(2, 2, false, false);
        var uniOnly = MatchingScore.ForOpening(2, 2, true, false);
        var uniAndFaculty = MatchingScore.ForOpening(2, 2, true, true);
        var facultyWithoutUni = MatchingScore.ForOpening(2, 2, false, true);

        uniOnly.ShouldBe(baseScore + MatchingScore.SameUniversityBonus);
        uniAndFaculty.ShouldBe(baseScore + MatchingScore.SameUniversityBonus + MatchingScore.SameFacultyBonus);
        facultyWithoutUni.ShouldBe(baseScore);
    }

    [Fact]
    public void Project_score_uses_best_opening_plus_capped_extra_skills()
    {
        var singleOpening = MatchingScore.ForProject(2, 2, 2, false, false);
        var withExtraSkill = MatchingScore.ForProject(2, 2, 3, false, false);
        var cappedExtras = MatchingScore.ForProject(2, 2, 20, false, false);

        singleOpening.ShouldBe(70);
        withExtraSkill.ShouldBe(70 + MatchingScore.ExtraProjectSkillWeight);
        cappedExtras.ShouldBe(70 + MatchingScore.MaxExtraProjectSkills * MatchingScore.ExtraProjectSkillWeight);
    }

    [Fact]
    public void Candidate_score_prioritizes_available_over_busy()
    {
        var available = MatchingScore.ForCandidate(2, 2, UserAvailability.Available, false, false);
        var busy = MatchingScore.ForCandidate(2, 2, UserAvailability.Busy, false, false);

        available.ShouldBe(busy + MatchingScore.AvailableBonus);
    }

    [Fact]
    public void Match_campus_normalizes_whitespace_and_pairs_faculty_with_university()
    {
        var hostUnis = new HashSet<string> { "CAIRO UNIVERSITY" };
        var hostFaculties = new HashSet<(string, string)> { ("CAIRO UNIVERSITY", "ENGINEERING") };

        MatchingScore.MatchCampus("  cairo   University ", " engineering ", hostUnis, hostFaculties)
            .ShouldBe((true, true));

        MatchingScore.MatchCampus("Cairo University", "Science", hostUnis, hostFaculties)
            .ShouldBe((true, false));

        // Same faculty name at a different university must NOT count as same faculty
        MatchingScore.MatchCampus("Alexandria University", "Engineering", hostUnis, hostFaculties)
            .ShouldBe((false, false));

        MatchingScore.MatchCampus(null, "Engineering", hostUnis, hostFaculties)
            .ShouldBe((false, false));
    }

    // ---------- Validators ----------

    [Fact]
    public void Suggest_members_requires_exactly_one_target()
    {
        Validate(new SuggestMembersQuery()).IsValid.ShouldBeFalse();
        Validate(new SuggestMembersQuery(OpeningId: Guid.NewGuid(), ProjectId: Guid.NewGuid())).IsValid.ShouldBeFalse();
        Validate(new SuggestMembersQuery(OpeningId: Guid.NewGuid())).IsValid.ShouldBeTrue();
        Validate(new SuggestMembersQuery(ProjectId: Guid.NewGuid())).IsValid.ShouldBeTrue();
        Validate(new SuggestMembersQuery(TeamId: Guid.NewGuid())).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Search_validators_reject_invalid_sort_and_too_many_or_empty_filter_ids()
    {
        var tooMany = Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToArray();

        Validate(new ListProjectsQuery(SkillIds: tooMany)).IsValid.ShouldBeFalse();
        Validate(new ListProjectsQuery(TechnologyIds: [Guid.Empty])).IsValid.ShouldBeFalse();
        Validate(new ListProjectsQuery(Sort: (SearchSort)99)).IsValid.ShouldBeFalse();
        Validate(new ListProjectsQuery(Sort: SearchSort.Relevant, SkillIds: [Guid.NewGuid()])).IsValid.ShouldBeTrue();

        Validate(new ListTeamsQuery(SkillIds: tooMany)).IsValid.ShouldBeFalse();
        Validate(new ListTeamsQuery(Sort: (SearchSort)99)).IsValid.ShouldBeFalse();
        Validate(new ListTeamsQuery(Sort: SearchSort.Newest, HasOpenings: true)).IsValid.ShouldBeTrue();

        Validate(new BrowseOpeningsQuery(SkillIds: [Guid.Empty])).IsValid.ShouldBeFalse();
        Validate(new BrowseOpeningsQuery(Sort: (SearchSort)99)).IsValid.ShouldBeFalse();
        Validate(new BrowseOpeningsQuery(Sort: SearchSort.Relevant)).IsValid.ShouldBeTrue();

        Validate(new RecommendProjectsQuery(Page: 0)).IsValid.ShouldBeFalse();
        Validate(new RecommendOpeningsQuery(PageSize: 101)).IsValid.ShouldBeFalse();
    }
}
