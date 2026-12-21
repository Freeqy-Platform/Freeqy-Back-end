# Freeqy Back-end Roadmap

> آخر تحديث: 2026-12-21 (المرحلة 3.3 Moderation و Trust). المالك: back-end (مطور واحد). الهدف: تجهيز المنصة للنشر العام، وبعدها التوسع للفريلانس.

## الرؤية

- **دلوقتي:** طلاب وخريجين يلاقوا فريق أو مشروع (مشاريع تخرج، مشاريع للـ CV)، ويتعاونوا عليه بـ Tasks ورسائل واجتماعات و Milestones.
- **بعدين:** فرق دائمة تشتغل فريلانس، وعملاء ينشروا شغل، وعقود ودفع (Paymob + Stripe).

## القرارات المتفق عليها

| الموضوع | القرار |
|---|---|
| Architecture | **Clean Architecture** كـ big refactor قبل أي feature جديدة |
| Application layer | **CQRS** (Command/Query + Handler) و pipeline behaviors. المكتبة: `Mediator` (martinothamar, MIT, source-generated) بدل MediatR (بقت مدفوعة تجارياً) |
| API contract | مفيش frontend لسه، فالـ routes والـ responses تتغير بحرية |
| Team | كيان مستقل **من المرحلة 1**، والمشروع ينتمي لـ Team أو لمستخدم |
| مشاريع التخرج | Supervisor role، و template جاهز للـ milestones، وبيانات الجامعة/الكلية/سنة التخرج في البروفايل |
| تخزين الملفات | **Cloudinary** خلف interface اسمها `IFileStorage` |
| الدفع (مستقبلاً) | **Paymob** (مصر) و **Stripe Connect** (دولي)، الاتنين خلف `IPaymentGateway` |
| Features هتتشال | Track Requests flow، و Badges و BadgeAssignmentJob، و Read receipts لكل رسالة (تتبدل بـ `LastReadAt` لكل مشارك) |
| Features هتفضل | Project Channels، و DMs، و Meetings، و Notifications |

**افتراض محتاج تأكيد:** مفيش داتا production، فمسموح نمسح الـ migrations ونبدأ بـ `InitialCreate` جديد بعد الـ refactor.

---

## المرحلة 0: Hardening سريع على الكود الحالي (2-3 أيام)

الهدف: نقفل الثغرات قبل أي نشر، حتى لو الكود هيتنقل بعدين. كل بند هنا لازم يتنقل معانا للـ architecture الجديدة كـ test.

- [x] Commit الشغل الموجود على `chore/remove-ai-and-hardening` (شيل الـ AI، وتصحيح أسماء `Configurations` و `Persistence` و `DependencyInjection`).
- [x] `GET /projects`: يرجّع `Public` بس، إلا لو الـ caller عضو أو owner. ومفيش أي حد غير الأعضاء يقدر يفلتر بـ `Private`.
- [x] `GET /projects/{id}`: يستبعد المحذوف soft-delete، ويمنع الـ Private عن غير الأعضاء.
- [x] Meetings: `[Authorize]` على كل الـ endpoints، وشيك عضوية في الـ GET. وصاحب المشروع يقدر يعدّل ويمسح أي meeting.
- [x] Public profile منفصل (من غير email و phone). البيانات الكاملة في `GET /users/me` بس.
- [x] `POST /projects/categories` و `POST /projects/technologies` للـ Admin بس.
- [x] `PUT /projects/{id}` يتحط عليه `[Authorize]`. و `ChangeProjectStatus` يستخدم `GetActiveProjects` ويرجّع `Forbidden` مش `NoAuthenticate`.
- [x] CORS: الـ origins تتقري من config (`Cors:AllowedOrigins`).
- [x] SignalR:
  - `OnMessageReceived` يقرا `access_token` للـ path `/hubs/*`.
  - typing يتبعت لـ group المحادثة بس، و presence لجهات الاتصال أو أعضاء المحادثات بس.
  - الشيك إن المستخدم participant قبل ما يتضاف للـ group.
- [x] تحديث MailKit لـ 4.18.2 (ثغرة GHSA-9j88).
- [x] Global exception handler (`IExceptionHandler` و ProblemDetails) و `/health`.
- [x] compose: `ASPNETCORE_ENVIRONMENT` و `JWT_KEY` بيتقروا من `.env`، و 1433 مربوط على `127.0.0.1` بس. (Development فضل الـ default للتشغيل المحلي؛ أي نشر عام لازم يبقى Production.)

---

## المرحلة 1: Clean Architecture Refactor (3-5 أسابيع)

### هيكل الـ Solution

```
src/
  Freeqy.Domain/          Entities, Value Objects, Enums, Domain Events, Domain Errors. مفيش أي dependency.
  Freeqy.Application/     Features/<Module>/<UseCase>/{Command|Query, Handler, Validator, Response}
                          Abstractions: IApplicationDbContext, ICurrentUser, IFileStorage, IEmailSender,
                                        IRealtimeNotifier, IDateTimeProvider, IJwtProvider
                          Behaviors: Validation, Logging, Transaction (UnitOfWork), Authorization
  Freeqy.Infrastructure/  EF Core (DbContext + Configurations + Migrations), Identity, JWT, OAuth,
                          MailKit, Cloudinary, SignalR notifier, Background jobs (Outbox, cleanup)
  Freeqy.Api/             Controllers (رفيعة: ترسل Command/Query بس), Hubs, Middleware, Program.cs
tests/
  Freeqy.Domain.UnitTests/
  Freeqy.Application.UnitTests/
  Freeqy.Api.IntegrationTests/      WebApplicationFactory + Testcontainers (SQL Server)
  Freeqy.ArchitectureTests/         NetArchTest: Domain ما يعتمدش على حاجة، و Application ما يعتمدش على Infrastructure
```

### قرارات تقنية داخل الـ refactor

- **Data access:** `IApplicationDbContext` بيعرض DbSets للـ Application، من غير Generic Repository. ده أبسط لمطور واحد ومتوافق مع Clean Architecture بشكل عملي.
- **IDs:** `Guid` (v7) كنوع حقيقي في كل الـ entities، بدل `string` و `int` و `long` المختلطين. والـ strongly-typed IDs اختيارية.
- **Domain model غني:** القواعد جوه الـ entity. مثلاً `Project.AddMember()` و `Project.ChangeStatus()` و `Team.Invite()` بترجع `Result` بدل ما المنطق يبقى في الـ services.
- **Authorization مركزي:**
  - أدوار المشروع enum: `Owner`، `Lead`، `Member`، `Supervisor`.
  - أدوار الـ Team enum: `Owner`، `Admin`، `Member`.
  - `IProjectAccessService` و `IAuthorizedRequest` behavior بيعمل الشيك قبل الـ handler.
- **Domain Events و Outbox:** الـ notifications والـ realtime والإيميلات تتبعت من event handlers بدل ما تتنادى جوه كل service.
- **Soft delete:** global query filter على `ISoftDeletable`. و `CreatedAt`/`UpdatedAt` بـ interceptor (`IAuditable`).
- **Pagination و Search:** كل الـ lists paginated (فيه `GET /users` مش paginated دلوقتي).
- **Logging:** Serilog structured logging، و correlation id.

### ترتيب نقل الـ Modules

كل module يتنقل كامل ومعاه integration tests قبل اللي بعده.

1. **Identity & Auth:** register، login، refresh، OAuth Google/GitHub، confirm email، reset password. ✅ (الأساس + Identity، شوف docs/adr/0001-clean-architecture.md)
2. **Users/Profile:** profile، الصور على Cloudinary، skills، education، certificates، social links، track (قائمة ثابتة)، والحقول الجديدة: `University`، `Faculty`، `GraduationYear`، `IsStudent`. ✅
3. **Catalog (Admin):** Tracks، Skills، Technologies، Categories. ✅
4. **Teams (جديد):** Team، TeamMember، دعوات الفريق. ✅
5. **Projects:** CRUD، visibility، status، members، invitations. المشروع `OwnerType`: User أو Team، ونقل المشروع من User لـ Team. ✅
6. **Messaging:** DMs، محادثة الفريق والمشروع، Channels (عامة وخاصة)، و `LastReadAt` بدل read receipts، و SignalR hub على `/hubs/chat`. ✅
7. **Notifications:** In-app و SignalR (`/hubs/notifications`) و preferences، وتنظيف الـ notifications القديمة بـ background job بدل NotificationCleanupJob القديم. ✅
8. **Meetings:** اجتماعات للمشروع أو الـ Team، و attendees و RSVP، و reminder قبل الاجتماع بـ background job، و notifications. ✅

التنضيف: اتمسح `Freeqy-APIs/` و `Freeqy-APIs.Tests/`، والـ Dockerfile بقى في `src/Freeqy.Api`، والـ compose بيشغّل الـ API الجديدة، والـ solution بقى اسمها `Freeqy.sln`. ✅ **المرحلة 1 خلصت.**

**هيتشال وما يتنقلش:** TrackRequests، Badges و BadgeAssignmentJob، MessageReadReceipts، Tags/UserTags، `UserProjectHistory` (يتبدل بـ Activity log في المرحلة 2).

### Definition of Done للمرحلة

- [x] كل الـ endpoints شغالة على الهيكل الجديد، و `Freeqy-APIs` القديم اتمسح.
- الـ architecture tests ناجحة، و integration tests لكل module (على الأقل: happy path، وunauthorized، وforbidden).
- CI بيشغّل الـ tests كلها، والـ Docker image بيتبني.

---

## المرحلة 2: Features التعاون والـ Team Finding (4-6 أسابيع)

### 2.1 Openings و Join Requests (أعلى أولوية) ✅

- [x] `Opening` للمشروع أو للـ Team: Title (مثلاً "Flutter Developer")، Skills من الـ catalog، عدد الأماكن، Status (Open/Filled/Closed) بيتحوّل لـ Filled لوحده، وتاريخ قفل اختياري.
- [x] `JoinRequest`: المستخدم يقدّم برسالة اختيارية، ويقدر يسحبها. الـ Owner/Lead (أو Owner/Admin الـ Team) يقبل أو يرفض بسبب اختياري، والقبول بيدخّله Member.
- [x] Notifications و domain events: طلب جديد للـ managers، والقبول والرفض لصاحب الطلب. ولما الـ Opening تتملى أو تتقفل أو المشروع يتمسح، الطلبات الـ pending بتترفض لوحدها.
- التفاصيل والقرارات في `docs/HANDOFF.md`.

### 2.2 Discovery و Matching (من غير AI) ✅

- [x] بحث Full-Text Search على SQL Server (`mssql-server-fts` مع Docker image مخصصة في `docker/mssql-fts/Dockerfile`) في المشاريع والـ Teams والـ Openings بالـ keyword والـ category والـ technologies والـ skills المطلوبة والجامعة و`hasOpenings`، مع ترتيب (`Newest` / `Relevant`) وpagination، وإتاحة البحث العام بدون تسجيل دخول مع إخفاء الـ private.
- [x] "مشاريع مناسبة ليك" و"Openings مناسبة ليك" (`/api/v1/discovery/projects` و`/api/v1/discovery/openings`): score حسب تطابق الـ skills الـ Approved مع `OpeningSkills` المفتوحة + bonus لنفس الجامعة والكلية، مع استبعاد المشاريع الـ private و`Archived`/`Completed` واللي المستخدم عضو فيها أو مقدّم/مدعو عليها.
- [x] "أعضاء مقترحين" للـ Opening والمشروع والـ Team (`/suggested-members` للـ managers بس): score بالتطابق + أولوية `Available` + نفس الجامعة/الكلية، مع استبعاد الأعضاء الحاليين والـ pending requests/invitations والمحظورين و`NotLookingForProjects` (وكمان استبعاد `NotLookingForProjects` افتراضياً في `GET /api/v1/users`)، ومن غير إظهار email أو phone.
- التفاصيل والقرارات في `docs/HANDOFF.md`.

### 2.3 Tasks و Kanban ✅

- [x] `TaskItem` لكل مشروع: Title، Description، لحد 5 Assignees من أعضاء المشروع، Status ثابت (Todo/InProgress/Review/Done)، Priority، DueDate، Labels خاصة بالمشروع (الـ managers بيديروها)، و Position للـ drag & drop. أي عضو يعمل ويعدّل ويحرّك، والمسح (soft) لصاحب الـ Task أو الـ Owner/Lead. المشروع الـ Archived أو Completed الـ board بتاعه read-only.
- [x] `TaskComment` مع @mentions، و Checklist items (لحد 50).
- [x] Realtime للـ board على `/hubs/board` (group لكل مشروع)، و notifications للـ assignment والكومنت والـ mention، وتذكير قبل الـ DueDate بيوم.
- ربط Task بـ Milestone اتأجل لـ 2.4. التفاصيل والقرارات في `docs/HANDOFF.md`.

### 2.4 Milestones و مشاريع التخرج ✅

- [x] `Milestone`: Title، Description، DueDate، Status (Planned → InProgress → Submitted → Approved أو ChangesRequested)، ولحد 10 Deliverables (لينكات). الـ managers بيديروها، ولحد 30 لكل مشروع.
- [x] `ProjectType`: Graduation / Personal / Freelance. مشروع Graduation بيتعمل له template milestones تلقائي: Proposal، SRS، Design، Implementation، Documentation، Demo، Defense.
- [x] ربط Task بـ Milestone (مسح الـ Milestone بيفك الربط)، وعدد الـ Tasks والـ Done منها على كل Milestone.
- [x] **Supervisor:**
  - يتدعى بالإيميل حتى لو مش مسجّل، ويقبل بعد ما يأكد نفس الإيميل. لحد 2 لكل مشروع.
  - يقرا كل حاجة في المشروع حتى لو private.
  - يعلّق على الـ Milestones ويعمل لها Approve أو يطلب تعديلات (والـ managers كمان).
  - ما يقدرش يعدّل Tasks، ومش عضو (لا chat ولا meetings).
- التفاصيل والقرارات في `docs/HANDOFF.md`.

### 2.5 Resources و Files ✅

- [x] `ProjectResource`: لينك (GitHub، Figma، Drive) أو ملف مرفوع على Cloudinary. أي عضو يضيف، وصاحبه أو الـ Owner/Lead يعدّل ويمسح. لحد 100 لكل مشروع.
- [x] الأنواع المسموحة: صور (JPEG/PNG/WebP/GIF)، PDF، DOCX/XLSX/PPTX، TXT/MD، ZIP. الحد 10 ميجا للملف، والنوع بيتشيك من الـ bytes مش من الامتداد بس.
- [x] مرفقات في الـ Tasks (لحد 20) وفي الرسائل (لحد 5 في الرسالة). كل ملفات المشروع لحد 250 ميجا، وملفات الـ DMs ومحادثات الـ Team لحد 250 ميجا لكل مستخدم.
- [x] الملفات private على Cloudinary، والـ API بيرجّع لينك تحميل موقّع بينتهي بعد ساعة، لمين ليه صلاحية بس. الـ Supervisor يقرا وينزّل بس.
- [x] مسح المشروع بيمسح ملفاته، والـ Archived/Completed بيخليها read-only.
- التفاصيل والقرارات في `docs/HANDOFF.md`.

### 2.6 Activity Log ✅

- [x] `ActivityEntry` لكل مشروع بيتبني من الـ domain events: الـ Tasks (اتعملت، اتحركت، خلصت، اتمسحت)، الأعضاء والـ Supervisors (دخول، خروج، شيل، تغيير دور)، الـ Milestones (اتعملت، بدأت، اتسلّمت، Approve أو تعديلات، اتفتحت تاني)، المشروع (اتعمل، اتعدّل، تغيير status، اتنقل لـ Team)، الـ Resources، والـ Meetings.
- [x] `GET projects/{id}/activity` للأعضاء والـ Supervisor بس (public 403، private 404)، و`GET activity/mine` feed شخصي لكل مشاريعي، مع فلتر بالـ category والـ actor وpagination.
- [x] حركة نفس الـ task من نفس الشخص خلال 10 دقايق بتتدمج في entry واحدة. Realtime بـ `ActivityAdded` على `/hubs/board`. الاحتفاظ دايماً، والمشروع الممسوح الـ activity بتاعته بتستخبى.
- التفاصيل والقرارات في `docs/HANDOFF.md`. **المرحلة 2 خلصت.**

---

## المرحلة 3: Portfolio وتجهيز النشر العام (2-3 أسابيع)

التقسيم: 3.1 Public Portfolio، و3.2 Endorsements و Showcase، و3.3 Moderation و Trust، و3.4 Production readiness، و3.5 Deploy. كل مرحلة فرعية ليها برانش و PR.

- **Public Portfolio:**
  - [x] صفحة public للمستخدم بالـ username (من غير تسجيل دخول)، فيها المشاريع الـ public (Active و Completed)، والدور (الحالي أو الأخير)، والمساهمة من الـ Activity Log (tasks اتعملت وخلصت، milestones اتسلّمت واتعملها approve، وعدد الـ activity)، والـ technologies، وقائمة منفصلة للمشاريع اللي كان Supervisor عليها. المستخدم يقدر يخبّي مشروع أو يخلي الـ portfolio كله private. ✅ (3.1، التفاصيل في `docs/HANDOFF.md`)
  - [x] Endorsement من الـ Owner/Lead أو الـ Supervisor على مساهمة العضو في مشروع Active أو Completed: نص (20-1000 حرف) ولحد 3 skills، واحد لكل كاتب وعضو ومشروع. العضو يوافق أو يرفض، ويقدر يخبّي اللي وافق عليه. الكاتب يعدّل (يرجع للموافقة) أو يمسح. يظهر في الـ portfolio (مش للمشاريع الـ private)، وعدده في الـ public profile، وفيه notifications. ✅ (3.2)
  - [x] صفحة Showcase للمشروع المكتمل (anonymous): ملخص ووصف markdown، لينك demo و repo ولحد 5 لينكات تانية، لحد 8 صور public بترتيب و cover، والأعضاء بأدوارهم ومساهماتهم. الـ Owner/Lead يعدّلوها وينشروها، وبتظهر بس لما المشروع يبقى Public و Completed. مسح المشروع بيمسحها بصورها، والـ portfolio بيربط بيها. ✅ (3.2، التفاصيل في `docs/HANDOFF.md`)
- [x] **Moderation و Trust:** report على المستخدم والمشروع والـ team والرسالة والـ endorsement والـ showcase (أسباب ثابتة، Open/InReview/Resolved/Dismissed)، و block كامل في الاتجاهين بين المستخدمين (DMs، دعوات، endorsements، join requests، بحث، بروفايل، portfolio)، و admin dashboard (إحصائيات، مستخدمين، طابور reports بإجراءات: مسح المحتوى أو suspend أو block الحساب)، و rate limits للـ routes الحساسة مع Retry-After. ✅ (3.3، التفاصيل في `docs/HANDOFF.md`)
- **Production readiness:** ✅ (3.4، التفاصيل في `docs/HANDOFF.md` و `docs/operations.md`)
  - [x] Secrets في env vars، والـ API بيرفض يقوم في Production لو secret ناقص أو placeholder أو localhost.
  - [x] HTTPS و HSTS ورا proxy (ForwardedHeaders)، و security headers و CSP.
  - [x] Backups للداتابيز (scripts و service اختياري بيحتفظ 7 أيام)، و monitoring (OpenTelemetry و Serilog و Seq، و `/health/ready`، و correlation id).
  - [x] Email templates نهائية بـ layout واحد ونسخة نص، وإيميلات الحساب (ترحيب، تغيير الباسورد، المسح، الـ block).
  - [x] شروط الاستخدام والخصوصية بنسخ وقبول، وتصدير الحساب JSON، ومسح الحساب بعد 14 يوم مع anonymize.
- [x] **Deploy:** Docker و CI/CD (build، test، push image على GHCR، deploy بـ SSH) على staging تلقائي ثم production بموافقة، على VPS واحد بـ Caddy و rollback تلقائي. ✅ (3.5، التفاصيل في `docs/deployment.md`. الـ pipeline جاهز، والنشر الفعلي مستني الـ VPS والدومين والـ secrets من صاحب المشروع)

---

## المرحلة 4: الفريلانس (بعد النشر وجمع feedback)

- **Client:** نوع حساب أو role، و Organization اختيارية، وبروفايل عميل.
- **Job Posting:** Title، Description، Skills، Budget (fixed/hourly)، Deadline، Visibility.
- **Proposal:** من فرد أو Team، فيه سعر ومدة و milestones مقترحة ورسالة.
- **Contract:** يتعمل من Proposal مقبول، و Milestones بمبالغ، و Status workflow (Active، Submitted، Approved، Disputed، Completed).
- **Payments:**
  - `IPaymentGateway` وتحته implementation لـ Paymob (EGP، wallets، cards) و Stripe Connect (دولي و payouts).
  - Escrow لكل milestone: الفلوس تتحجز عند البداية وتتحرر عند الـ approval.
  - Webhooks idempotent، و ledger داخلي للمعاملات.
- **Reviews و Ratings:** في الاتجاهين بعد العقد، وتأثيرها على الـ ranking في البحث.
- **Verification:** توثيق الإيميل والتليفون، وبعدين KYC للدفع (حسب متطلبات Paymob و Stripe).
- **Disputes:** فتح نزاع على milestone، وتدخل الأدمن.

---

## أسئلة مفتوحة (هتتسأل وقت ما نوصلها)

- هل فيه داتا حقيقية على أي سيرفر لازم نحافظ عليها، ولا نبدأ migrations من الصفر؟
- الـ Supervisor: لازم يكون حسابه موثّق (إيميل جامعي)؟
- العمولة على الفريلانس: نسبة من العميل، ولا من الفريق، ولا الاتنين؟
- Hosting المستهدف للنشر (Azure، أو VPS، أو غيره)؟ ده بيأثر على الـ monitoring والـ secrets.
