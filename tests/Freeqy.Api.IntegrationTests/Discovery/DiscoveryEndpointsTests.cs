using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Openings;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Catalog;
using Freeqy.Application.Features.Discovery;
using Freeqy.Application.Features.Openings;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Users;
using Freeqy.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Discovery;

[Collection(ApiCollection.Name)]
public sealed class DiscoveryEndpointsTests(FreeqyApiFactory factory)
{
    private sealed record IdResponse(Guid Id);

    private static string Token(string prefix) => $"{prefix}{Guid.NewGuid().ToString("N")[..8]}";

    // ---------- Full-Text Search & Sorting ----------

    [Fact]
    public async Task Full_text_search_ranks_name_above_description_matches_openings_supports_arabic_and_hides_private()
    {
        // Confirm SQL Server Full-Text Search is actually installed in the test container
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var ftsInstalled = await db.Database
                .SqlQueryRaw<int>("SELECT CAST(SERVERPROPERTY('IsFullTextInstalled') AS int) AS [Value]")
                .SingleAsync();
            ftsInstalled.ShouldBe(1);
        }

        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var anonymous = factory.CreateClient();
        var keyword = Token("Quantum");
        var skillId = await OpeningsScenario.CreateSkill(factory);

        // Older project with keyword in Name -> highest relevance rank
        var titleMatchId = await CreateProjectAsync(owner, name: $"{keyword} Mobile Platform", description: "Graduation app");
        await Task.Delay(30);
        // Newer project with keyword only in Description -> lower relevance rank, but newer
        var descMatchId = await CreateProjectAsync(owner, name: $"Campus Portal {Token("P")}", description: $"Uses {keyword} telemetry pipelines");
        await Task.Delay(30);
        // Project with keyword only inside a taking-requests Opening
        var openingHostId = await CreateProjectAsync(owner, name: $"Lab Tracker {Token("P")}", description: "Student lab scheduler");
        var openingId = await OpeningsScenario.CreateForProject(owner, openingHostId,
            OpeningsScenario.Body([skillId], title: $"{keyword} Engineer"));
        // Project whose only matching opening is closed -> must not match
        var closedHostId = await CreateProjectAsync(owner, name: $"Closed Host {Token("P")}", description: "Nothing matching here");
        var closedOpeningId = await OpeningsScenario.CreateForProject(owner, closedHostId,
            OpeningsScenario.Body([skillId], title: $"{keyword} Closed Role"));
        (await owner.Client.PostAsync($"/api/v1/openings/{closedOpeningId}/close", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        // Private project with keyword in Name -> hidden from outsiders and anonymous
        var privateId = await CreateProjectAsync(owner, name: $"{keyword} Secret Project", visibility: "Private");
        var privateOpeningId = await OpeningsScenario.CreateForProject(owner, privateId,
            OpeningsScenario.Body([skillId], title: $"{keyword} Secret Role"));

        // Arabic text project
        var arabicWord = $"مبادرة{Guid.NewGuid().ToString("N")[..6]}";
        var arabicProjectId = await CreateProjectAsync(owner, name: $"{arabicWord} طلابية", description: "منصة لمشاريع التخرج");

        await factory.WaitForFullTextAsync();

        // Relevant sort: title match beats description-only match; opening-text host included; closed/private excluded
        var relevant = await (await anonymous.GetAsync($"/api/v1/projects?search={keyword}&sort=Relevant"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        relevant.Items.Select(p => p.Id).ShouldContain(titleMatchId);
        relevant.Items.Select(p => p.Id).ShouldContain(descMatchId);
        relevant.Items.Select(p => p.Id).ShouldContain(openingHostId);
        relevant.Items.Select(p => p.Id).ShouldNotContain(closedHostId);
        relevant.Items.Select(p => p.Id).ShouldNotContain(privateId);
        relevant.Items.Select(p => p.Id).ToList().IndexOf(titleMatchId)
            .ShouldBeLessThan(relevant.Items.Select(p => p.Id).ToList().IndexOf(descMatchId));

        // Newest sort: newer project comes before older title-match project
        var newest = await (await anonymous.GetAsync($"/api/v1/projects?search={keyword}&sort=Newest"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        newest.Items.Select(p => p.Id).ToList().IndexOf(openingHostId)
            .ShouldBeLessThan(newest.Items.Select(p => p.Id).ToList().IndexOf(descMatchId));
        newest.Items.Select(p => p.Id).ToList().IndexOf(descMatchId)
            .ShouldBeLessThan(newest.Items.Select(p => p.Id).ToList().IndexOf(titleMatchId));

        // Prefix search works
        var prefix = await (await anonymous.GetAsync($"/api/v1/projects?search={keyword[..10]}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        prefix.Items.Select(p => p.Id).ShouldContain(titleMatchId);

        // Arabic Full-Text search works
        var arabic = await (await anonymous.GetAsync($"/api/v1/projects?search={Uri.EscapeDataString(arabicWord)}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        arabic.Items.ShouldHaveSingleItem().Id.ShouldBe(arabicProjectId);

        // Punctuation-only query never throws 500
        var emptyPunct = await (await anonymous.GetAsync("/api/v1/projects?search=!!!---"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        emptyPunct.Items.ShouldBeEmpty();

        // Owner still sees their own private project in search, outsider does not
        var ownerSearch = await (await owner.Client.GetAsync($"/api/v1/projects?search={keyword}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        ownerSearch.Items.Select(p => p.Id).ShouldContain(privateId);

        var outsiderSearch = await (await outsider.Client.GetAsync($"/api/v1/projects?search={keyword}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        outsiderSearch.Items.Select(p => p.Id).ShouldNotContain(privateId);

        // Public opening browse and details work anonymously, while private openings return 404
        var browseAnon = await (await anonymous.GetAsync($"/api/v1/openings?search={keyword}"))
            .ReadAsync<PagedResponse<OpeningSummaryResponse>>();
        browseAnon.Items.ShouldHaveSingleItem().Id.ShouldBe(openingId);
        browseAnon.Items[0].MyRequest.ShouldBeNull();

        (await anonymous.GetAsync($"/api/v1/openings/{openingId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync($"/api/v1/projects/{openingHostId}/openings")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync($"/api/v1/openings/{privateOpeningId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.GetAsync($"/api/v1/projects/{privateId}/openings")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Multi-filter Search (Projects, Teams, Openings) ----------

    [Fact]
    public async Task Projects_teams_and_openings_filter_by_skills_technologies_university_and_hasOpenings()
    {
        var cairoOwner = await factory.CreateUserAsync("Nour", "Cairo");
        var alexOwner = await factory.CreateUserAsync("Omar", "Alex");
        var lead = await factory.CreateUserAsync("Salma", "Lead");
        var uniCairo = $"CairoUni{Guid.NewGuid().ToString("N")[..6]}";
        var uniAlex = $"AlexUni{Guid.NewGuid().ToString("N")[..6]}";
        await UpdateProfileAsync(cairoOwner, university: uniCairo, faculty: "Engineering");
        await UpdateProfileAsync(alexOwner, university: uniAlex, faculty: "Science");
        await UpdateProfileAsync(lead, university: uniAlex, faculty: "Engineering");

        var categoryA = await CreateCatalogItemAsync("categories");
        var categoryB = await CreateCatalogItemAsync("categories");
        var techA = await CreateCatalogItemAsync("technologies");
        var techB = await CreateCatalogItemAsync("technologies");
        var skillA = await OpeningsScenario.CreateSkill(factory);
        var skillB = await OpeningsScenario.CreateSkill(factory);

        // Team owned by cairoOwner -> owns a project where only lead (Alex) is a direct project member
        var teamKeyword = Token("Orbit");
        var teamId = await CreateTeamAsync(cairoOwner, name: $"{teamKeyword} Guild", description: "Distributed systems");
        await MessagingScenario.JoinTeam(cairoOwner, teamId, lead, "Admin");
        var privateTeamId = await CreateTeamAsync(cairoOwner, name: $"{teamKeyword} Secret", visibility: "Private");

        var teamOpeningId = await OpeningsScenario.CreateForTeam(cairoOwner, teamId, OpeningsScenario.Body([skillA], title: "Systems Dev"));
        await OpeningsScenario.CreateForTeam(cairoOwner, privateTeamId, OpeningsScenario.Body([skillA], title: "Hidden Dev"));

        var teamProjectId = await CreateProjectAsync(lead, categoryId: categoryA, technologyIds: [techA], teamId: teamId);
        var teamProjectOpeningId = await OpeningsScenario.CreateForProject(lead, teamProjectId, OpeningsScenario.Body([skillA]));

        var otherProjectId = await CreateProjectAsync(alexOwner, categoryId: categoryB, technologyIds: [techB]);
        await OpeningsScenario.CreateForProject(alexOwner, otherProjectId, OpeningsScenario.Body([skillB]));

        var noOpeningProjectId = await CreateProjectAsync(cairoOwner, categoryId: categoryA, technologyIds: [techA]);

        var archivedProjectId = await CreateProjectAsync(cairoOwner, categoryId: categoryA, technologyIds: [techA]);
        await OpeningsScenario.CreateForProject(cairoOwner, archivedProjectId, OpeningsScenario.Body([skillA]));
        (await cairoOwner.Client.PutJsonAsync($"/api/v1/projects/{archivedProjectId}/status", new { status = "Archived" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await factory.WaitForFullTextAsync();
        var anon = factory.CreateClient();

        // Projects: university matches team-owned project through owning team Owner; hasOpenings excludes noOpening and archived
        var byUniAndOpenings = await (await anon.GetAsync($"/api/v1/projects?university={uniCairo}&hasOpenings=true"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        byUniAndOpenings.Items.Select(p => p.Id).ShouldBe([teamProjectId]);

        // Projects: multi-skill + multi-technology filters
        var bySkills = await (await anon.GetAsync($"/api/v1/projects?skillIds={skillA}&skillIds={skillB}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        bySkills.Items.Select(p => p.Id).ShouldBe([otherProjectId, teamProjectId], ignoreOrder: true);
        bySkills.Items.Select(p => p.Id).ShouldNotContain(noOpeningProjectId);
        bySkills.Items.Select(p => p.Id).ShouldNotContain(archivedProjectId);

        var byTech = await (await anon.GetAsync($"/api/v1/projects?technologyIds={techA}&technologyIds={techB}&categoryId={categoryB}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        byTech.Items.ShouldHaveSingleItem().Id.ShouldBe(otherProjectId);

        // Teams: FTS search + university + skillIds + hasOpenings, hiding private teams
        var teams = await (await anon.GetAsync($"/api/v1/teams?search={teamKeyword}&university={uniCairo}&skillIds={skillA}&hasOpenings=true&sort=Relevant"))
            .ReadAsync<PagedResponse<TeamSummaryResponse>>();
        teams.Items.ShouldHaveSingleItem().Id.ShouldBe(teamId);

        // Openings: university + categoryId + skillIds
        var openingsByCategory = await (await anon.GetAsync($"/api/v1/openings?university={uniCairo}&categoryId={categoryA}&skillIds={skillA}"))
            .ReadAsync<PagedResponse<OpeningSummaryResponse>>();
        openingsByCategory.Items.ShouldHaveSingleItem().Id.ShouldBe(teamProjectOpeningId);

        var teamOpeningsOnly = await (await anon.GetAsync($"/api/v1/openings?hostType=Team&university={uniCairo}&skillIds={skillA}"))
            .ReadAsync<PagedResponse<OpeningSummaryResponse>>();
        teamOpeningsOnly.Items.ShouldHaveSingleItem().Id.ShouldBe(teamOpeningId);
    }

    // ---------- Recommendations ("مشاريع مناسبة ليك") ----------

    [Fact]
    public async Task Recommended_projects_and_openings_score_by_skills_and_campus_and_exclude_ineligible_hosts()
    {
        var uni = $"RecUni{Guid.NewGuid().ToString("N")[..6]}";
        var otherUni = $"OtherUni{Guid.NewGuid().ToString("N")[..6]}";

        var seeker = await factory.CreateUserAsync("Seeker", "One");
        var noSkillsUser = await factory.CreateUserAsync("Blank", "User");
        var sameCampusOwner = await factory.CreateUserAsync("Host", "Same");
        var otherCampusOwner = await factory.CreateUserAsync("Host", "Other");

        await UpdateProfileAsync(seeker, university: uni, faculty: "CS");
        await UpdateProfileAsync(sameCampusOwner, university: uni, faculty: "CS");
        await UpdateProfileAsync(otherCampusOwner, university: otherUni, faculty: "CS");

        var s1 = await OpeningsScenario.CreateSkill(factory);
        var s2 = await OpeningsScenario.CreateSkill(factory);
        var s3 = await OpeningsScenario.CreateSkill(factory);
        var s4 = await OpeningsScenario.CreateSkill(factory);

        // Seeker has approved [s1, s2] plus a pending suggestion that must not count
        var pending = await (await seeker.Client.PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name = Token("Pend") }))
            .ReadAsync<CatalogItemResponse>();
        (await seeker.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { s1, s2, pending.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // User with only a pending skill gets empty recommendations
        (await noSkillsUser.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { pending.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // 1. Best match: [s1, s2] + same university & faculty -> 70 + 15 + 10 = 95
        var bestProject = await CreateProjectAsync(sameCampusOwner);
        var bestOpening = await OpeningsScenario.CreateForProject(sameCampusOwner, bestProject, OpeningsScenario.Body([s1, s2]));

        // 2. Same skills [s1, s2], different university -> 70
        var otherUniProject = await CreateProjectAsync(otherCampusOwner);
        var otherUniOpening = await OpeningsScenario.CreateForProject(otherCampusOwner, otherUniProject, OpeningsScenario.Body([s1, s2]));

        // 3. Partial match: [s1, s3, s4] (1/3) -> 20 + 10 = 30
        var partialProject = await CreateProjectAsync(otherCampusOwner);
        var partialOpening = await OpeningsScenario.CreateForProject(otherCampusOwner, partialProject, OpeningsScenario.Body([s1, s3, s4]));

        // 4. Public team opening -> appears in recommended openings
        var publicTeam = await CreateTeamAsync(sameCampusOwner);
        var teamOpening = await OpeningsScenario.CreateForTeam(sameCampusOwner, publicTeam, OpeningsScenario.Body([s1]));

        // --- Ineligible hosts that MUST be excluded ---
        var privateProject = await CreateProjectAsync(sameCampusOwner, visibility: "Private");
        await OpeningsScenario.CreateForProject(sameCampusOwner, privateProject, OpeningsScenario.Body([s1, s2]));

        var archivedProject = await CreateProjectAsync(sameCampusOwner);
        await OpeningsScenario.CreateForProject(sameCampusOwner, archivedProject, OpeningsScenario.Body([s1, s2]));
        (await sameCampusOwner.Client.PutJsonAsync($"/api/v1/projects/{archivedProject}/status", new { status = "Archived" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var completedProject = await CreateProjectAsync(sameCampusOwner);
        await OpeningsScenario.CreateForProject(sameCampusOwner, completedProject, OpeningsScenario.Body([s1, s2]));
        (await sameCampusOwner.Client.PutJsonAsync($"/api/v1/projects/{completedProject}/status", new { status = "Completed" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var memberProject = await CreateProjectAsync(sameCampusOwner);
        await MessagingScenario.JoinProject(sameCampusOwner, memberProject, seeker);
        await OpeningsScenario.CreateForProject(sameCampusOwner, memberProject, OpeningsScenario.Body([s1, s2]));

        var appliedProject = await CreateProjectAsync(sameCampusOwner);
        var appliedOpening = await OpeningsScenario.CreateForProject(sameCampusOwner, appliedProject, OpeningsScenario.Body([s1, s2]));
        await OpeningsScenario.Apply(seeker, appliedOpening);

        var invitedProject = await CreateProjectAsync(sameCampusOwner);
        await OpeningsScenario.CreateForProject(sameCampusOwner, invitedProject, OpeningsScenario.Body([s1, s2]));
        (await sameCampusOwner.Client.PostJsonAsync($"/api/v1/projects/{invitedProject}/invitations", new { userId = seeker.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

        var closedOpeningProject = await CreateProjectAsync(sameCampusOwner);
        var closedOpening = await OpeningsScenario.CreateForProject(sameCampusOwner, closedOpeningProject, OpeningsScenario.Body([s1, s2]));
        (await sameCampusOwner.Client.PostAsync($"/api/v1/openings/{closedOpening}/close", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Recommended projects: exact order and scores, no ineligible projects
        var projects = await (await seeker.Client.GetAsync("/api/v1/discovery/projects?pageSize=100"))
            .ReadAsync<PagedResponse<RecommendedProjectResponse>>();
        projects.Items.Select(x => x.Project.Id).ShouldBe([bestProject, otherUniProject, partialProject]);
        projects.Items[0].Score.ShouldBe(95);
        projects.Items[0].SameUniversity.ShouldBeTrue();
        projects.Items[0].SameFaculty.ShouldBeTrue();
        projects.Items[0].MatchedSkills.Count.ShouldBe(2);
        projects.Items[1].Score.ShouldBe(70);
        projects.Items[1].SameUniversity.ShouldBeFalse();
        projects.Items[1].SameFaculty.ShouldBeFalse();
        projects.Items[2].Score.ShouldBe(30);

        // Same-university filter and pagination
        var sameUniOnly = await (await seeker.Client.GetAsync("/api/v1/discovery/projects?sameUniversity=true"))
            .ReadAsync<PagedResponse<RecommendedProjectResponse>>();
        sameUniOnly.Items.ShouldHaveSingleItem().Project.Id.ShouldBe(bestProject);

        var paged = await (await seeker.Client.GetAsync("/api/v1/discovery/projects?page=2&pageSize=1"))
            .ReadAsync<PagedResponse<RecommendedProjectResponse>>();
        paged.TotalCount.ShouldBe(3);
        paged.HasNextPage.ShouldBeTrue();
        paged.Items.ShouldHaveSingleItem().Project.Id.ShouldBe(otherUniProject);

        // Recommended openings include both projects and teams, ordered by score
        var openings = await (await seeker.Client.GetAsync("/api/v1/discovery/openings?pageSize=100"))
            .ReadAsync<PagedResponse<RecommendedOpeningResponse>>();
        // teamOpening matches 1/1 + sameUni + sameFac = 50 + 25 = 75 -> ranks between bestOpening (95) and otherUniOpening (70)
        openings.Items.Select(x => x.Opening.Id).ShouldBe([bestOpening, teamOpening, otherUniOpening, partialOpening]);
        openings.Items[1].Score.ShouldBe(75);

        // User with no approved skills gets empty lists
        var emptyProjects = await (await noSkillsUser.Client.GetAsync("/api/v1/discovery/projects"))
            .ReadAsync<PagedResponse<RecommendedProjectResponse>>();
        emptyProjects.Items.ShouldBeEmpty();
        emptyProjects.TotalCount.ShouldBe(0);

        var emptyOpenings = await (await noSkillsUser.Client.GetAsync("/api/v1/discovery/openings"))
            .ReadAsync<PagedResponse<RecommendedOpeningResponse>>();
        emptyOpenings.Items.ShouldBeEmpty();
    }

    // ---------- Suggested Members ("أعضاء مقترحين") ----------

    [Fact]
    public async Task Suggested_members_ranks_candidates_excludes_ineligible_and_never_leaks_private_contact_info()
    {
        var uni = $"SugUni{Guid.NewGuid().ToString("N")[..6]}";
        var otherUni = $"OtherSugUni{Guid.NewGuid().ToString("N")[..6]}";

        var owner = await factory.CreateUserAsync("Mgr", "Owner");
        var lead = await factory.CreateUserAsync("Mgr", "Lead");
        await UpdateProfileAsync(owner, university: uni, faculty: "Engineering");

        var s1 = await OpeningsScenario.CreateSkill(factory);
        var s2 = await OpeningsScenario.CreateSkill(factory);
        var s3 = await OpeningsScenario.CreateSkill(factory);

        var projectId = await CreateProjectAsync(owner);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");
        var opening1 = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([s1, s2], title: "Backend"));
        var opening2 = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([s3], title: "DevOps"));

        // Candidates
        var best = await factory.CreateUserAsync("Best", "Match");
        await UpdateProfileAsync(best, availability: "Available", university: uni, faculty: "Engineering", phone: "+20 100 999 8888");
        await SetSkillsAsync(best, s1, s2);

        var busySameUni = await factory.CreateUserAsync("Busy", "SameUni");
        await UpdateProfileAsync(busySameUni, availability: "Busy", university: uni, faculty: "Science");
        await SetSkillsAsync(busySameUni, s1, s2);

        var otherUniSameFacName = await factory.CreateUserAsync("Other", "Uni");
        await UpdateProfileAsync(otherUniSameFacName, availability: "Available", university: otherUni, faculty: "Engineering");
        await SetSkillsAsync(otherUniSameFacName, s1, s2);

        var devOpsOnly = await factory.CreateUserAsync("DevOps", "Only");
        await UpdateProfileAsync(devOpsOnly, availability: "Available", university: otherUni, faculty: "CS");
        await SetSkillsAsync(devOpsOnly, s3);

        // Excluded users (all hold [s1, s2])
        var existingMember = await factory.CreateUserAsync("Existing", "Member");
        await SetSkillsAsync(existingMember, s1, s2);
        await MessagingScenario.JoinProject(owner, projectId, existingMember);

        var pendingApplicant = await factory.CreateUserAsync("Pending", "Applicant");
        await SetSkillsAsync(pendingApplicant, s1, s2);
        await OpeningsScenario.Apply(pendingApplicant, opening1);

        var pendingInvitee = await factory.CreateUserAsync("Pending", "Invitee");
        await SetSkillsAsync(pendingInvitee, s1, s2);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = pendingInvitee.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

        var notLooking = await factory.CreateUserAsync("Not", "Looking");
        await UpdateProfileAsync(notLooking, availability: "NotLookingForProjects", university: uni, faculty: "Engineering");
        await SetSkillsAsync(notLooking, s1, s2);

        var blocked = await factory.CreateUserAsync("Blocked", "User");
        await SetSkillsAsync(blocked, s1, s2);
        var admin = await factory.CreateAdminClientAsync();
        (await admin.PostJsonAsync($"/api/v1/users/{blocked.Id}/block", new { reason = "spam" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Opening 1 suggested members (Lead can also view!):
        // Scores: best = 70 + 10 (Avail) + 25 (Uni+Fac) = 105
        //         busySameUni = 70 + 0 (Busy) + 15 (Uni) = 85
        //         otherUniSameFacName = 70 + 10 (Avail) + 0 = 80
        var openingResp = await lead.Client.GetAsync($"/api/v1/openings/{opening1}/suggested-members?pageSize=100");
        openingResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var rawJson = await openingResp.Content.ReadAsStringAsync();
        rawJson.ShouldNotContain(best.Email);
        rawJson.ShouldNotContain("999 8888");

        var suggested = await openingResp.ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        suggested.Items.Select(x => x.UserId).ShouldBe([best.Id, busySameUni.Id, otherUniSameFacName.Id]);
        suggested.Items[0].Score.ShouldBe(105);
        suggested.Items[0].SameUniversity.ShouldBeTrue();
        suggested.Items[0].SameFaculty.ShouldBeTrue();
        suggested.Items[1].Score.ShouldBe(85);
        suggested.Items[1].SameUniversity.ShouldBeTrue();
        suggested.Items[1].SameFaculty.ShouldBeFalse();
        suggested.Items[2].Score.ShouldBe(80);
        suggested.Items[2].SameUniversity.ShouldBeFalse();
        suggested.Items[2].SameFaculty.ShouldBeFalse();

        // Filters: sameUniversity, sameFaculty, availability
        var sameUni = await (await owner.Client.GetAsync($"/api/v1/openings/{opening1}/suggested-members?sameUniversity=true"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        sameUni.Items.Select(x => x.UserId).ShouldBe([best.Id, busySameUni.Id]);

        var sameFac = await (await owner.Client.GetAsync($"/api/v1/openings/{opening1}/suggested-members?sameFaculty=true"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        sameFac.Items.ShouldHaveSingleItem().UserId.ShouldBe(best.Id);

        var availOnly = await (await owner.Client.GetAsync($"/api/v1/openings/{opening1}/suggested-members?availability=Available"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        availOnly.Items.Select(x => x.UserId).ShouldBe([best.Id, otherUniSameFacName.Id]);

        // Project-level suggested members aggregates skills across BOTH openings (so devOpsOnly appears!)
        var forProject = await (await owner.Client.GetAsync($"/api/v1/projects/{projectId}/suggested-members?pageSize=100"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        forProject.Items.Select(x => x.UserId).ShouldContain(devOpsOnly.Id);
        forProject.Items.Select(x => x.UserId).ShouldContain(best.Id);
        forProject.Items.Select(x => x.UserId).ShouldNotContain(existingMember.Id);
        forProject.Items.Select(x => x.UserId).ShouldNotContain(pendingApplicant.Id);
        forProject.Items.Select(x => x.UserId).ShouldNotContain(pendingInvitee.Id);
        forProject.Items.Select(x => x.UserId).ShouldNotContain(notLooking.Id);
        forProject.Items.Select(x => x.UserId).ShouldNotContain(blocked.Id);

        // Closing an opening returns empty suggestions for that opening
        (await owner.Client.PostAsync($"/api/v1/openings/{opening2}/close", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var closedSuggested = await (await owner.Client.GetAsync($"/api/v1/openings/{opening2}/suggested-members"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        closedSuggested.Items.ShouldBeEmpty();

        // Team-level suggested members works and excludes team members and pending team invitations
        var teamId = await CreateTeamAsync(owner);
        await OpeningsScenario.CreateForTeam(owner, teamId, OpeningsScenario.Body([s1]));
        (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = busySameUni.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

        var forTeam = await (await owner.Client.GetAsync($"/api/v1/teams/{teamId}/suggested-members?pageSize=100"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        forTeam.Items.Select(x => x.UserId).ShouldContain(best.Id);
        forTeam.Items.Select(x => x.UserId).ShouldNotContain(busySameUni.Id);
        forTeam.Items.Select(x => x.UserId).ShouldNotContain(notLooking.Id);
        forTeam.Items.Select(x => x.UserId).ShouldNotContain(blocked.Id);
    }

    // ---------- User search availability default ----------

    [Fact]
    public async Task User_search_excludes_not_looking_by_default_and_includes_when_explicitly_filtered()
    {
        var marker = Token("Avail");
        var available = await factory.CreateUserAsync(firstName: marker, lastName: "Open");
        var busy = await factory.CreateUserAsync(firstName: marker, lastName: "Busy");
        var notLooking = await factory.CreateUserAsync(firstName: marker, lastName: "Closed");
        await UpdateProfileAsync(available, firstName: marker, lastName: "Open", availability: "Available", university: "Cairo University", faculty: $"Fac{marker}");
        await UpdateProfileAsync(busy, firstName: marker, lastName: "Busy", availability: "Busy", university: "Cairo University", faculty: $"Fac{marker}");
        await UpdateProfileAsync(notLooking, firstName: marker, lastName: "Closed", availability: "NotLookingForProjects", university: "Cairo University", faculty: $"Fac{marker}");

        var defaultSearch = await (await available.Client.GetAsync($"/api/v1/users?search={marker}&faculty=Fac{marker}"))
            .ReadAsync<PagedResponse<UserSummaryResponse>>();
        defaultSearch.Items.Select(u => u.Id).ShouldBe([available.Id, busy.Id], ignoreOrder: true);

        var explicitNotLooking = await (await available.Client.GetAsync($"/api/v1/users?search={marker}&availability=NotLookingForProjects"))
            .ReadAsync<PagedResponse<UserSummaryResponse>>();
        explicitNotLooking.Items.ShouldHaveSingleItem().Id.ShouldBe(notLooking.Id);
    }

    // ---------- Auth: 401, 403, 404 & Private isolation ----------

    [Fact]
    public async Task Discovery_enforces_401_403_and_404_including_private_hosts()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var anonymous = factory.CreateClient();
        var skillId = await OpeningsScenario.CreateSkill(factory);

        var publicProject = await CreateProjectAsync(owner);
        await MessagingScenario.JoinProject(owner, publicProject, member);
        var publicOpening = await OpeningsScenario.CreateForProject(owner, publicProject, OpeningsScenario.Body([skillId]));

        var publicTeam = await CreateTeamAsync(owner);
        await MessagingScenario.JoinTeam(owner, publicTeam, member, "Member");
        await OpeningsScenario.CreateForTeam(owner, publicTeam, OpeningsScenario.Body([skillId]));

        var privateProject = await CreateProjectAsync(owner, visibility: "Private");
        var privateOpening = await OpeningsScenario.CreateForProject(owner, privateProject, OpeningsScenario.Body([skillId]));
        var privateTeam = await CreateTeamAsync(owner, visibility: "Private");
        await OpeningsScenario.CreateForTeam(owner, privateTeam, OpeningsScenario.Body([skillId]));

        // 401 Unauthorized for anonymous callers
        (await anonymous.GetAsync("/api/v1/discovery/projects")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/discovery/openings")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/openings/{publicOpening}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/projects/{publicProject}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/teams/{publicTeam}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // 403 Forbidden for plain members and public outsiders
        foreach (var caller in new[] { member, outsider })
        {
            (await caller.Client.GetAsync($"/api/v1/openings/{publicOpening}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await caller.Client.GetAsync($"/api/v1/projects/{publicProject}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await caller.Client.GetAsync($"/api/v1/teams/{publicTeam}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        // 404 NotFound for outsiders on private hosts (never reveals existence)
        (await outsider.Client.GetAsync($"/api/v1/openings/{privateOpening}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/projects/{privateProject}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/teams/{privateTeam}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // 404 NotFound for missing ids
        (await owner.Client.GetAsync($"/api/v1/openings/{Guid.NewGuid()}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.GetAsync($"/api/v1/teams/{Guid.NewGuid()}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Private host owners CAN get suggested members for their private host
        (await owner.Client.GetAsync($"/api/v1/openings/{privateOpening}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await owner.Client.GetAsync($"/api/v1/projects/{privateProject}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await owner.Client.GetAsync($"/api/v1/teams/{privateTeam}/suggested-members")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // ---------- Helpers ----------

    private async Task<Guid> CreateCatalogItemAsync(string list)
    {
        var admin = await factory.CreateAdminClientAsync();
        var response = await admin.PostJsonAsync($"/api/v1/catalog/{list}", new { name = Token(list) });
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private async Task<Guid> CreateProjectAsync(
        TestAccount owner,
        string? name = null,
        string? description = "Graduation project",
        string visibility = "Public",
        Guid? categoryId = null,
        Guid[]? technologyIds = null,
        Guid? teamId = null)
    {
        var body = new
        {
            name = name ?? Token("Project"),
            description,
            visibility,
            categoryId = categoryId ?? await CreateCatalogItemAsync("categories"),
            technologyIds = technologyIds ?? [],
            teamId
        };
        var response = await owner.Client.PostJsonAsync("/api/v1/projects", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private static async Task<Guid> CreateTeamAsync(
        TestAccount owner, string? name = null, string? description = "Student team", string visibility = "Public")
    {
        var response = await owner.Client.PostJsonAsync("/api/v1/teams", new
        {
            name = name ?? Token("Team"),
            description,
            visibility
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private static async Task UpdateProfileAsync(
        TestAccount user,
        string firstName = "Test",
        string lastName = "User",
        string availability = "Available",
        string? university = null,
        string? faculty = null,
        string? phone = null)
    {
        var response = await user.Client.PutJsonAsync("/api/v1/users/me", new
        {
            firstName,
            lastName,
            availability,
            isStudent = university is not null,
            university,
            faculty,
            graduationYear = university is not null ? 2027 : (int?)null,
            phoneNumber = phone
        });
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private static async Task SetSkillsAsync(TestAccount user, params Guid[] skillIds)
    {
        var response = await user.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds });
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }
}
