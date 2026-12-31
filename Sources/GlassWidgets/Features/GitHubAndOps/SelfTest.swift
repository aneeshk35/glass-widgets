#if DEBUG
import Foundation

/// Checks the parsing, ranking and safety rules of this group against made-up replies in the
/// documented shapes. Returns what failed.
enum GitHubAndOpsSelfTest {
    private(set) static var checks = 0

    static func run() -> [String] {
        checks = 0
        var failed: [String] = []
        func check(_ name: String, _ ok: Bool) { checks += 1; if !ok { failed.append(name) } }
        github(check)
        pulls(check)
        builds(check)
        tickets(check)
        deploys(check)
        errors(check)
        return failed
    }

    private static func json(_ s: String) -> Any? { try? JSONSerialization.jsonObject(with: Data(s.utf8), options: .fragmentsAllowed) }
    private static func object(_ s: String) -> [String: Any] { json(s) as? [String: Any] ?? [:] }
    private static func iso(_ d: Date) -> String { ISO8601DateFormatter().string(from: d) }
    private static func reply(_ status: Int, _ body: String, _ headers: [String: String] = [:]) -> Net.Reply {
        Net.Reply(status: status, data: Data(body.utf8), headers: headers)
    }

    // MARK: gh

    private static func github(_ check: (String, Bool) -> Void) {
        func kind(_ status: Int32, _ out: String, _ err: String, timedOut: Bool = false) -> OpsProblem.Kind {
            GitHubOps.classify(Shell.Output(status: status, out: out, err: err, timedOut: timedOut)).kind
        }
        check("gh: no account", kind(4, "", "To get started with GitHub CLI, please run:  gh auth login") == .signedOut)
        check("gh: expired token", kind(1, #"{"message":"Bad credentials","status":"401"}"#, "gh: Bad credentials (HTTP 401)") == .signedOut)
        check("gh: primary limit", kind(1, "", "gh: API rate limit exceeded for user ID 1.") == .limited)
        check("gh: secondary limit", kind(1, "", "gh: You have exceeded a secondary rate limit. (HTTP 403)") == .limited)
        check("gh: limit in reply", kind(1, #"{"errors":[{"type":"RATE_LIMITED"}]}"#, "gh: x") == .limited)
        check("gh: offline", kind(1, "", "error connecting to api.github.com\ncheck your internet connection or https://githubstatus.com") == .offline)
        check("gh: refused connection", kind(1, "", "Post \"https://api.github.com/graphql\": dial tcp: connect: connection refused") == .offline)
        check("gh: slow", kind(15, "", "", timedOut: true) == .offline)
        check("gh: server error", kind(1, "", "gh: HTTP 502") == .failed)
        let sso = GitHubOps.classify(Shell.Output(status: 1, out: #"{"message":"Resource protected by organization SAML enforcement."}"#, err: "gh: Resource protected (HTTP 403)"))
        check("gh: status and reason", sso.http == 403 && sso.reason == "Resource protected by organization SAML enforcement.")
        check("gh: merge refusal", GitHubOps.refusal(json(#"{"data":{"mergePullRequest":null},"errors":[{"message":"Head branch was modified."}]}"#)) == "Head branch was modified.")
        check("graphql: whole", GitHubOps.reply(json(#"{"data":{"viewer":{"login":"a"}}}"#))?.partial == false)
        check("graphql: partial", GitHubOps.reply(json(#"{"data":{"mine":{"nodes":[]}},"errors":[{"type":"FORBIDDEN"}]}"#))?.partial == true)
        check("graphql: empty is a failure", GitHubOps.reply(json(#"{"data":{"mergePullRequest":null},"errors":[{"message":"x"}]}"#)) == nil)
        check("graphql: limited is a failure", GitHubOps.reply(json(#"{"data":{"mine":{}},"errors":[{"type":"RATE_LIMITED"}]}"#)) == nil)
    }

    // MARK: Pull requests

    private static func pr(_ id: String = "PR_1", mergeable: String = "MERGEABLE", state: String = "CLEAN", decision: String? = "APPROVED",
                           checks: String? = "SUCCESS", votes: [String] = ["APPROVED"], permission: String = "WRITE", queue: Bool = false,
                           inQueue: Bool = false, auto: Bool = false, squash: Bool = true, usual: String = "SQUASH", head: String = "abc",
                           draft: Bool = false, open: Bool = true, updated: String = "2026-01-10T10:00:00Z") -> [String: Any] {
        ["id": id, "number": 12, "title": "Made up", "url": "https://github.com/acme/api/pull/12", "isDraft": draft, "state": open ? "OPEN" : "MERGED",
         "updatedAt": updated, "headRefOid": head, "mergeable": mergeable, "mergeStateStatus": state,
         "reviewDecision": decision as Any? ?? NSNull(), "isInMergeQueue": inQueue, "isMergeQueueEnabled": queue,
         "autoMergeRequest": auto ? ["enabledAt": "2026-01-10T10:00:00Z"] : NSNull(),
         "latestOpinionatedReviews": ["nodes": votes.map { ["state": $0] }],
         "commits": ["nodes": [["commit": ["statusCheckRollup": checks.map { ["state": $0] as Any } ?? NSNull()]]]],
         "repository": ["nameWithOwner": "acme/api", "viewerPermission": permission, "viewerDefaultMergeMethod": usual,
                        "mergeCommitAllowed": true, "squashMergeAllowed": squash, "rebaseMergeAllowed": false]]
    }

    private static func pulls(_ check: (String, Bool) -> Void) {
        typealias S = PullRequestsStore
        check("pr: ready", S.need(pr()) == .ready)
        check("pr: hooks still ready", S.need(pr(state: "HAS_HOOKS")) == .ready)
        check("pr: unknown is checking", S.need(pr(mergeable: "UNKNOWN", state: "UNKNOWN")) == .checking)
        check("pr: failing", S.need(pr(state: "UNSTABLE", checks: "FAILURE")) == .failing)
        check("pr: pending isn't ready", S.need(pr(state: "BLOCKED", checks: "PENDING")) == nil)
        check("pr: a repository without checks", S.need(pr(checks: nil)) == .ready && S.need(pr(decision: nil, checks: nil, votes: [])) == .unreviewed)
        check("pr: checks still to come", S.need(pr(state: "BLOCKED", checks: nil)) == nil && S.need(pr(state: "UNSTABLE", checks: "EXPECTED")) == nil && S.need(pr(checks: "PENDING")) == nil)
        check("pr: no merging here without checks", S.method(pr(checks: nil)) == nil)
        check("pr: blocked isn't ready", S.need(pr(state: "BLOCKED")) == nil)
        check("pr: behind", S.need(pr(state: "BEHIND")) == .behind)
        check("pr: conflict", S.need(pr(mergeable: "CONFLICTING", state: "DIRTY")) == .conflict)
        check("pr: changes", S.need(pr(state: "BLOCKED", decision: "CHANGES_REQUESTED")) == .changes)
        check("pr: waiting for review", S.need(pr(state: "BLOCKED", decision: "REVIEW_REQUIRED", votes: [])) == nil)
        check("pr: approved without a rule", S.need(pr(decision: nil)) == .ready)
        check("pr: refused without a rule", S.need(pr(decision: nil, votes: ["APPROVED", "CHANGES_REQUESTED"])) == .changes)
        check("pr: nobody reviewed", S.need(pr(decision: nil, votes: [])) == .unreviewed)
        check("pr: in queue", S.need(pr(inQueue: true)) == nil)
        check("pr: merges by itself", S.need(pr(auto: true)) == nil)
        check("pr: draft", S.need(pr(draft: true)) == nil)
        check("pr: merged", S.need(pr(open: false)) == nil)
        check("method: usual", S.method(pr()) == "SQUASH")
        check("method: allowed one", S.method(pr(squash: false)) == "MERGE")
        check("method: read only", S.method(pr(permission: "READ")) == nil)
        check("method: queue", S.method(pr(queue: true)) == nil)

        var data: [String: Any] = [
            "reviews": ["issueCount": 31, "nodes": [["id": "R1", "number": 3, "title": "Look", "url": "https://github.com/acme/web/pull/3",
                                                     "updatedAt": "2026-01-09T10:00:00Z", "headRefOid": "f", "repository": ["nameWithOwner": "acme/web"]], NSNull()]],
            "mine": ["nodes": [pr("A"), pr("B", state: "UNSTABLE", checks: "ERROR"), pr("C", mergeable: "UNKNOWN", state: "UNKNOWN"), [String: Any]()]],
        ]
        let parsed = S.parse(data)
        check("list: order", parsed?.items.map(\.id) == ["R1", "B", "A", "C"])
        check("list: review total", parsed?.reviews == 31)
        check("list: only ready can merge", parsed?.items.filter { $0.method != nil }.map(\.id) == ["A"])
        data["mine"] = ["nodes": [pr("D", decision: nil, checks: nil, votes: [])]]
        check("list: never says passed without checks", S.parse(data)?.items.last?.reason == "No checks")
        data["mine"] = NSNull()
        check("list: half an answer is none", S.parse(data) == nil)

        if let item = parsed?.items.first(where: { $0.id == "A" }) {
            check("merge: same", S.stillSafe(pr("A"), as: item))
            check("merge: new commit", !S.stillSafe(pr("A", head: "def"), as: item))
            check("merge: new failure", !S.stillSafe(pr("A", checks: "FAILURE"), as: item))
            check("merge: checks gone", !S.stillSafe(pr("A", checks: nil), as: item))
            check("merge: approval gone", !S.stillSafe(pr("A", decision: "REVIEW_REQUIRED"), as: item))
            check("merge: still unknown", !S.stillSafe(pr("A", mergeable: "UNKNOWN"), as: item))
            check("merge: other method", !S.stillSafe(pr("A", squash: false), as: item))
            check("merge: gone", !S.stillSafe(NSNull(), as: item))
        } else { check("merge: item", false) }
    }

    // MARK: Builds

    private static func run(_ id: Int, _ status: String, _ conclusion: String?, _ start: Date, _ seconds: TimeInterval, workflow: Int = 7,
                            branch: String = "main", attempt: Int = 1, event: String = "push") -> [String: Any] {
        ["id": id, "name": "Tests", "status": status, "conclusion": conclusion as Any? ?? NSNull(), "run_started_at": iso(start), "created_at": iso(start),
         "updated_at": iso(start + seconds), "run_attempt": attempt, "workflow_id": workflow, "head_branch": branch, "event": event,
         "html_url": "https://github.com/acme/api/actions/runs/\(id)"]
    }

    private static func builds(_ check: (String, Bool) -> Void) {
        typealias S = CIRadarStore
        let now = Date()
        let list = [run(9, "in_progress", nil, now - 60, 0), run(8, "completed", "failure", now - 4_000, 90), run(7, "completed", "success", now - 8_000, 100),
                    run(6, "completed", "success", now - 9_000, 300), run(5, "completed", "success", now - 9_500, 200),
                    run(4, "completed", "success", now - 9_900, 5, attempt: 2),
                    run(20, "completed", "cancelled", now - 500, 10, branch: "fix"), run(19, "completed", "timed_out", now - 900, 50, branch: "fix"),
                    run(18, "completed", "failure", now - 200_000, 50, branch: "old")]
        let runs = S.parse(list, repo: "acme/api")
        check("ci: newest per branch", Set(runs.map(\.id)) == [9, 19, 18])
        check("ci: usual time is the median of first tries", runs.first { $0.id == 9 }?.typical == 200)
        check("ci: failed first, old dropped", S.ranked(runs, now: now).map(\.id) == [19, 9])
        let live = runs.first { $0.id == 9 }
        check("ci: progress", abs((live?.progress(at: now) ?? 0) - 0.3) < 0.02)
        check("ci: never full", live?.progress(at: now + 9_999) == 0.96)
        check("ci: phases", S.phase(status: "waiting", conclusion: nil) == .approval && S.phase(status: "completed", conclusion: "action_required") == .approval
              && S.phase(status: "pending", conclusion: nil) == .queued && S.phase(status: "completed", conclusion: "skipped") == nil)
        check("ci: broken file", S.parse([run(1, "completed", "startup_failure", now, 1)], repo: "a/b").first?.brokenFile == true)
        check("ci: push and pull request kept apart", S.parse([run(1, "completed", "failure", now - 9, 1), run(2, "completed", "success", now, 1, event: "pull_request")], repo: "a/b").count == 2)
        let day = now - 86_400, hour = [run(2, "completed", "success", now - 60, 5), run(1, "completed", "success", now - 3_600, 5)]
        check("ci: a full page of new builds isn't the whole day", !S.covers(hour, size: 2, since: day) && S.covers(hour, size: 3, since: day)
              && S.covers([hour[0], run(1, "completed", "success", now - 90_000, 5)], size: 2, since: day))
        check("ci: overlapping pages", S.parse([list[4], list[5], list[4], list[0]], repo: "a/b").first { $0.id == 9 }?.typical == nil)
        let jobs = json(#"[{"name":"e2e","steps":["Checkout flow","Upload"]},{"name":"lint","steps":[]}]"#)
        check("ci: failed step", S.failedStep(jobs) == "e2e / Checkout flow +1")
        check("ci: failed job without steps", S.failedStep(json(#"[{"name":"lint","steps":[]}]"#)) == "lint" && S.failedStep(json("[]")) == nil)
        if let bad = runs.first(where: { $0.id == 19 }) {
            check("rerun: same", S.stillFailed(run(19, "completed", "failure", now, 5, branch: "fix"), bad))
            check("rerun: already running", !S.stillFailed(run(19, "in_progress", nil, now, 5), bad))
            check("rerun: newer attempt", !S.stillFailed(run(19, "completed", "failure", now, 5, attempt: 2), bad))
        } else { check("rerun: run", false) }
        let events: [[String: Any]] = [["name": "acme/api", "at": iso(now - 100)], ["name": "acme/api", "at": iso(now - 900)],
                                       ["name": "acme/old", "at": iso(now - 20 * 86_400)], ["name": "acme/a b?x=1", "at": iso(now)]]
        let own: [Any] = [["nameWithOwner": "me/site", "pushedAt": iso(now - 50), "isArchived": false], ["nameWithOwner": "me/gone", "pushedAt": iso(now), "isArchived": true], NSNull()]
        check("ci: repositories", S.repoList(events: events, own: own, now: now) == ["me/site", "acme/api"])
    }

    // MARK: Tickets

    private static func tickets(_ check: (String, Bool) -> Void) {
        typealias S = NextTicketStore
        check("priority: names", S.priority(["P0"]) == .urgent && S.priority(["priority: high"]) == .high && S.priority(["prio/2"]) == .medium && S.priority(["low"]) == .low)
        check("priority: not by accident", S.priority(["high contrast", "bug", "area/low-level"]) == .none && S.priority(["v1", "node 1"]) == .none)
        check("priority: best wins", S.priority(["low", "critical"]) == .urgent)
        check("branch", S.branch(123, "Fix: the *Login* page, for José's team!") == "123-fix-the-login-page-for-jose-s-team")
        check("branch: length", S.branch(1, String(repeating: "word ", count: 40)).count <= 60 && !S.branch(1, String(repeating: "word ", count: 40)).hasSuffix("-"))
        let now = Date(), cal = Calendar.current
        func day(_ n: Int) -> String {
            let c = cal.dateComponents([.year, .month, .day], from: cal.date(byAdding: .day, value: n, to: now)!)
            return String(format: "%04d-%02d-%02d", c.year!, c.month!, c.day!)
        }
        check("due: words", S.dueText(S.day(day(0) + "T00:00:00Z")!, now: now) == "due today" && S.dueText(S.day(day(1))!, now: now) == "due tomorrow"
              && S.dueText(S.day(day(-3))!, now: now) == "3d overdue" && S.dueText(S.day(day(9))!, now: now) == "due in 9d")
        func node(_ n: Int, _ title: String, _ labels: [String], due: String? = nil, prs: Int = 0) -> [String: Any] {
            ["id": "I\(n)", "number": n, "title": title, "url": "https://github.com/acme/web/issues/\(n)", "updatedAt": iso(now - 999_999),
             "repository": ["nameWithOwner": "acme/web"], "labels": ["nodes": labels.map { ["name": $0] }],
             "milestone": due.map { ["dueOn": $0 + "T08:00:00Z"] as Any } ?? NSNull(), "closedByPullRequestsReferences": ["totalCount": prs]]
        }
        let gh = S.parseGitHub(["search": ["issueCount": 80, "nodes": [node(1, "Plain", []), node(2, "Urgent but blocked", ["urgent", "blocked"]),
                                                                       node(3, "High", ["P1"]), node(4, "Late", [], due: day(-1)), node(5, "Has a PR", ["P1"], prs: 1)]]])
        check("github: count", gh?.0.count == 5 && gh?.1 == 80)
        check("github: rank", S.ranked(gh?.0 ?? [], now: now).map(\.id) == ["I4", "I3", "I5", "I1", "I2"] || S.ranked(gh?.0 ?? [], now: now).map(\.id) == ["I4", "I3", "I5", "I2", "I1"])
        check("github: bad reply", S.parseGitHub(["search": NSNull()]) == nil)
        let linear = object("""
            {"data":{"viewer":{"assignedIssues":{"pageInfo":{"hasNextPage":true},"nodes":[
              {"id":"L1","identifier":"ENG-42","title":"Limit search","url":"https://linear.app/acme/issue/ENG-42","branchName":"sam/eng-42-limit-search","priority":1,
               "dueDate":"\(day(2))","updatedAt":"2026-01-10T10:00:00.000Z","state":{"type":"started"},"team":{"name":"Platform"},"projectMilestone":null,"labels":{"nodes":[]}},
              {"id":"L2","identifier":"ENG-43","title":"Later","url":"https://linear.app/acme/issue/ENG-43","branchName":"sam/eng-43","priority":0,
               "dueDate":null,"updatedAt":"2026-01-10T10:00:00.000Z","state":{"type":"backlog"},"team":{"name":"Platform"},"projectMilestone":{"targetDate":"\(day(30))"},"labels":{"nodes":[{"name":"Blocked"}]}}]}}}}
            """)
        let l = S.parseLinear(linear)
        check("linear: fields", l?.0.first?.priority == .urgent && l?.0.first?.branch == "sam/eng-42-limit-search" && l?.0.first?.started == true && l?.2 == true)
        check("linear: day", l?.0.first?.due.map { S.days(until: $0, now: now) } == 2 && l?.0.last?.due.map { S.days(until: $0, now: now) } == 30)
        check("linear: blocked and backlog", l?.0.last?.blocked == true && l?.0.last?.backlog == true)
        check("linear: key refused", S.linearProblem(reply(401, #"{"errors":[{"extensions":{"code":"AUTHENTICATION_ERROR"}}]}"#))?.kind == .badKey)
        check("linear: limited", S.linearProblem(reply(429, #"{"errors":[{"extensions":{"code":"RATELIMITED"}}]}"#, ["retry-after": "60"]))?.until != nil)
        check("no tickets: only sure when nothing was left out", S.empty(nil, partial: false).caption == "nothing assigned" && S.empty(nil, partial: true).caption == "none seen, some hidden"
              && S.empty(OpsProblem(.offline, "Linear"), partial: true).caption == "Linear unchecked")
        check("linear: fine", S.linearProblem(reply(200, #"{"data":{}}"#)) == nil)
    }

    // MARK: Deploys

    private static func deploys(_ check: (String, Bool) -> Void) {
        typealias S = DeployBoardStore
        func deploy(_ project: String, _ state: String, _ created: Int, extra: String = "") -> String {
            #"{"uid":"dpl_\#(created)","projectId":"\#(project)","name":"\#(project)-app","url":"x-\#(created).vercel.app","inspectorUrl":"https://vercel.com/acme/x/\#(created)","# +
            #""created":\#(created),"createdAt":\#(created),"readyState":"\#(state)","state":"\#(state)","target":"production","creator":{"uid":"u","username":"mira"},"# +
            #""meta":{"githubCommitRef":"main","githubCommitMessage":"Made up"}\#(extra)}"#
        }
        let t = 1_767_000_000_000
        let list = [deploy("a", "READY", t), deploy("a", "ERROR", t + 5_000), deploy("b", "CANCELED", t + 9_000), deploy("b", "READY", t + 1_000),
                    deploy("c", "BUILDING", t + 100, extra: #","buildingAt":\#(t + 200)"#), deploy("d", "BLOCKED", t + 200), deploy("e", "DELETED", t),
                    deploy("f", "READY", t + 1, extra: #","readySubstate":"STAGED""#)].joined(separator: ",")
        let found = S.deployments(json(#"{"deployments":[\#(list)],"pagination":{"count":8,"next":null,"prev":1}}"#), names: ["a": "storefront"]) ?? []
        let ranked = S.ranked(found)
        check("deploy: order", ranked.map(\.id) == ["c", "a", "d", "b", "f"])
        check("deploy: newest wins", ranked.first { $0.id == "a" }?.phase == .failed)
        check("deploy: cancelled doesn't hide the one before", ranked.first { $0.id == "b" }?.phase == .live)
        check("deploy: staged", ranked.last?.phase == .staged)
        check("deploy: names", ranked.first { $0.id == "a" }?.project == "storefront" && ranked[0].project == "c-app")
        check("deploy: branch, who, link", ranked[0].branch == "main" && ranked[0].who == "mira" && ranked[0].url == "https://vercel.com/acme/x/\(t + 100)")
        check("deploy: milliseconds", ranked[0].building == Date(timeIntervalSince1970: Double(t + 200) / 1000))
        check("deploy: bad reply", S.deployments(json(#"{"error":{}}"#), names: [:]) == nil)
        let project = #"{"id":"z","name":"landing","targets":{"production":{"id":"dpl_z","createdAt":\#(t),"readyState":"READY","url":"landing.vercel.app","creator":{"username":"sam"},"meta":{}}}}"#
        let bare = S.projects(json(#"[\#(project),{"id":"y","name":"empty","targets":{}}]"#)), paged = S.projects(json(#"{"projects":[\#(project)],"pagination":{"count":1,"next":null}}"#))
        check("projects: both shapes", bare?.list.map(\.project) == ["landing"] && bare?.names["y"] == "empty" && paged?.list == bare?.list)
        check("projects: link", bare?.list.first?.url == "https://landing.vercel.app")
        let live = ["z", "r"].map { #"{"id":"\#($0)","name":"\#($0)","targets":{"production":{"id":"dpl_\#($0)","createdAt":\#(t),"readyState":"READY","url":"x"}}}"# }.joined(separator: ",")
        let newest = S.deployments(json("{\"deployments\":[\(deploy("z", "CANCELED", t + 9)),\(deploy("q", "CANCELED", t + 9)),\(deploy("r", "ERROR", t + 9))]}"), names: [:]) ?? []
        let joined = S.joined(newest, S.projects(json("[\(live)]"))?.list ?? []).sorted { $0.id < $1.id }
        check("deploy: only cancelled ones don't hide what's live", joined.map(\.id) == ["q", "r", "z"] && joined.map(\.phase) == [.canceled, .failed, .live])
        func settled(_ states: [String], _ hidden: Int = 0) -> String {
            let list = states.enumerated().map { deploy("p\($0.offset)", $0.element, t) }.joined(separator: ",")
            return S.settled(S.deployments(json(#"{"deployments":[\#(list)]}"#), names: [:]) ?? [], hidden: hidden)
        }
        check("deploy: all deployed only when they are", settled(["READY", "READY"]) == "all deployed" && settled(["READY"]) == "deployed"
              && settled(["READY", "READY"], 1) == "deployed, 1 hidden" && settled(["READY", "CANCELED"]) == "1 live, 1 canceled" && settled(["CANCELED"]) == "deploy canceled")
        let teams = S.teams(json(#"{"teams":[{"id":"team_1","limited":false},{"id":"team_2","limited":true}]}"#))
        check("teams", teams.ids == ["team_1"] && teams.closed == 1)
        check("vercel: key refused", S.problem(reply(403, #"{"error":{"code":"forbidden","message":"Not authorized","invalidToken":true}}"#))?.kind == .badKey)
        check("vercel: no access", S.problem(reply(403, #"{"error":{"code":"forbidden","message":"Not authorized"}}"#))?.http == 403)
        check("vercel: limited", S.problem(reply(429, "{}", ["x-ratelimit-reset": "\(Int(Date().timeIntervalSince1970) + 60)"]))?.until != nil)
    }

    // MARK: Errors

    private static func errors(_ check: (String, Bool) -> Void) {
        typealias S = ErrorPulseStore
        let now = Date(), old = iso(now - 9_000_000), today = iso(now - 7_200)
        func issue(_ id: String, _ first: String, _ substatus: String, _ counts: [Int]) -> String {
            let points = counts.enumerated().map { "[\(1_767_000_000 + $0.offset * 3600),\($0.element)]" }.joined(separator: ",")
            // The outer firstSeen is always today: with a time range it's the first event in the range.
            return #"{"id":"\#(id)","title":"Error \#(id)","culprit":"","permalink":"https://sentry.io/issues/\#(id)","substatus":"\#(substatus)","count":"\#(counts.reduce(0, +))","# +
                #""userCount":3,"firstSeen":"\#(today)","lastSeen":"\#(today)","lifetime":{"count":"9","firstSeen":"\#(first)"},"project":{"slug":"web"},"stats":{"24h":[\#(points)]}}"#
        }
        let flat = Array(repeating: 2, count: 24), burst = Array(repeating: 1, count: 21) + [9, 12, 20], tiny = Array(repeating: 0, count: 20) + [1, 1, 2, 3]
        let list = S.parse(json("[" + [issue("1", old, "ongoing", flat), issue("2", today, "new", tiny), issue("3", old, "ongoing", burst),
                                       issue("4", old, "escalating", flat), issue("5", old, "regressed", tiny)].joined(separator: ",") + "]"), now: now) ?? []
        check("sentry: trends", list.map(\.trend) == [.steady, .new, .rising, .rising, .back])
        check("sentry: order", S.ranked(list).map(\.id) == ["3", "4", "2", "5", "1"])
        check("sentry: numbers", list.first?.events == 48 && list.first?.users == 3 && list.first?.hours.count == 24 && list.first?.project == "web")
        check("sentry: bad reply", S.parse(json(#"{"detail":"x"}"#), now: now) == nil)
        let url = S.address(server: "https://sentry.io", org: "My-Team", query: "is:unresolved", sort: "freq")
        check("sentry: address", url?.absoluteString.hasPrefix("https://sentry.io/api/0/organizations/my-team/issues/?query=is:unresolved&project=-1&statsPeriod=24h") == true)
        check("sentry: own server keeps its port", S.address(server: "https://sentry.example.com:9000", org: "a", query: "", sort: "date", period: "90d", limit: 1)?.absoluteString
              .hasPrefix("https://sentry.example.com:9000/api/0/organizations/a/issues/?query=&project=-1&statsPeriod=90d") == true)
        check("sentry: odd organization", S.address(server: "https://sentry.io", org: "a/../b", query: "", sort: "freq") == nil)
        check("sentry: refused", S.problem(reply(401, "{}"), host: "sentry.io")?.kind == .badKey && S.problem(reply(403, "{}"), host: "sentry.io")?.kind == .badKey)
        check("sentry: moved", S.problem(reply(302, "", ["location": "https://de.sentry.io/api/0/"]), host: "sentry.io")?.text.contains("de.sentry.io") == true)
        check("sentry: moved to another port", S.problem(reply(302, "", ["location": "https://s.example.com:9000/"]), host: "s.example.com")?.text.contains("s.example.com:9000") == true)
        check("locked key", OpsProblem(.locked, "Sentry").needsYou && OpsProblem(.locked, "Sentry").text.contains("Unlock it under Accounts"))
        check("sentry: limited", S.problem(reply(429, "{}", ["x-sentry-rate-limit-reset": "\(Int(now.timeIntervalSince1970) + 30)"]), host: "sentry.io")?.until != nil)
    }
}
#endif
