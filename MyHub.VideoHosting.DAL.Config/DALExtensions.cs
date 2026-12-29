using MyHub.VideoHosting.Contracts.Authorization;
﻿using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DAL.Repositories.OAuth;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using System;
using System.IO;
using System.Linq;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.DAL.Config
{
    public static class DALExtensions
    {
        /// <summary>
        /// Config switch for the MyHub marketing pages seeded at boot (the "showcase" home page and the
        /// "about" engine page, both MyHub sales copy). Default ON, so an instance that does not set it
        /// (MyHub dev/prod) behaves exactly as before. A co-hosted instance with its own brand sets
        /// <c>Seed__MarketingPages=false</c> and boots with no marketing pages at all.
        /// </summary>
        public const string MarketingSeedConfigKey = "Seed:MarketingPages";

        /// <summary>True unless <see cref="MarketingSeedConfigKey"/> is explicitly "false" (case-insensitive).
        /// Anything else, including an absent or unparsable value, keeps the historical behaviour (seed).</summary>
        public static bool IsMarketingSeedEnabled(IConfiguration configuration) =>
            !bool.TryParse(configuration[MarketingSeedConfigKey], out var enabled) || enabled;

        public static IServiceCollection AddDataAccessLayer(this IServiceCollection services, string connectionString)
        {
            services.AddDbContext<AppDbContext>(options =>
            {
                options.UseNpgsql(connectionString, npgsqlOptionsAction: npgsqlOptions =>
                {
                    npgsqlOptions.EnableRetryOnFailure(
                        maxRetryCount: 5,
                        maxRetryDelay: TimeSpan.FromSeconds(30),
                        errorCodesToAdd: null);
                });
            });

            // KAN-250: AddIdentity instead of AddDefaultIdentity (no Default UI). The cookie schemes, names and
            // ticket format are the same, so sessions issued before the switch stay valid (IdentityCookieContinuityTests).
            services.AddIdentity<MyHubUser, IdentityRole>(options =>
            {
                // AddDefaultIdentity set this implicitly. It shapes the AspNetUserLogins/AspNetUserTokens key columns,
                // so dropping it would change the EF model.
                options.Stores.MaxLengthForKeys = 128;
                options.SignIn.RequireConfirmedAccount = true;
                options.Tokens.AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider;
                // No ProviderMap entry here: AddDefaultTokenProviders (below) maps "Authenticator" to
                // AuthenticatorTokenProvider<MyHubUser> AFTER this delegate runs, so any mapping set here is
                // overwritten (KAN-221; pinned by AuthenticatorTwoFactorTests).
            })
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();

            // UseLegacyTypeNames: jobs stored before the CreativeCookies -> MyHub rename still load (HangfireLegacyTypeNames).
            services.AddHangfire(conf => conf.UseLegacyTypeNames().UsePostgreSqlStorage(
                options => options.UseNpgsqlConnection(connectionString)));

            services.AddScoped<IInvoiceNumsRepository, InvoiceNumsRepository>();
            services.AddScoped<IMerchantRepository, MerchantRepository>();
            services.AddScoped<ISubscriptionPlanRepository, SubscriptionPlanRepository>();
            services.AddScoped<IFilmsRepository, FilmsRepository>();
            services.AddScoped<ICreatorRepository, CreatorRepository>();
            services.AddScoped<ICommentRepository, CommentRepository>();
            services.AddScoped<IFeaturedRepository, FeaturedRepository>();
            services.AddScoped<IAboutPromoRepository, AboutPromoRepository>();
            services.AddScoped<IErrorLogsRepository, ErrorLogsRepository>();
            services.AddScoped<IUsersRepository, UsersRepository>();
            services.AddScoped<IConnectAccountsRepository, ConnectAccountsRepository>();
            services.AddScoped<IAuthorizationCodeRepository, AuthorizationCodeRepository>();
            services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
            services.AddScoped<IClientStore, ClientStore>();
            services.AddScoped<IAboutPageRepository, AboutPageRepository>();
            services.AddScoped<IContentPriceRepository, ContentPriceRepository>();
            services.AddScoped<IEntitlementRepository, EntitlementRepository>();
            services.AddScoped<ICollectionRepository, CollectionRepository>();
            services.AddScoped<IAddressRepository, AddressRepository>();
            services.AddScoped<IRegulationsRepository, RegulationsRepository>();
            services.AddScoped<IProcessingRepository, ProcessingRepository>();
            services.AddScoped<IInstanceSecretRepository, InstanceSecretRepository>();
            // The Stripe webhook consumer's idempotency gate (KAN-103).
            services.AddScoped<IProcessedStripeEventRepository, ProcessedStripeEventRepository>();
            // MyHub news. Announcements are read once per poll behind a 60 s cache header, so plain
            // scoped-over-the-request-DbContext is enough; no memory cache layer like ISettingsService's.
            services.AddScoped<IAnnouncementRepository, AnnouncementRepository>();
            // KAN-159 view counting (dedup rows + denormalised VideoMetadata.ViewCount).
            services.AddScoped<IVideoViewRepository, VideoViewRepository>();
            // KAN-160 likes (one row per user+video + denormalised VideoMetadata.LikeCount).
            services.AddScoped<IVideoLikeRepository, VideoLikeRepository>();
            // KAN-161 watchlist (one row per user+video, cascade with the video).
            services.AddScoped<IWatchlistRepository, WatchlistRepository>();
            // KAN-162 watch progress (one row per user+video, upsert, cascade with the video).
            services.AddScoped<IWatchProgressRepository, WatchProgressRepository>();

            return services;
        }

        public static WebApplication MigrateAndPopulateDatabase(this WebApplication app, string adminEmail, string? adminPassword)
        {
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Database.Migrate();

                // MyHub news: turn the .changes/*.md release notes shipped in the image into
                // announcements, once each. Runs immediately after Migrate() (the tables must exist) and
                // BEFORE the rest of the seeding, which is slower and unrelated.
                //
                // Belt-and-braces non-fatal: the seeder already swallows per-file failures, and this outer
                // catch covers everything else (an unreadable directory, a provider fault). An instance
                // must never refuse to boot over release-note prose — the migration gate above is the only
                // startup step allowed to fail the container.
                try
                {
                    var changesLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(AnnouncementSeeder).FullName!);
                    AnnouncementSeeder
                        .SeedAsync(db, ResolveChangesDirectory(app), changesLogger, DateTime.UtcNow)
                        .GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[startup] announcement seed skipped (non-fatal): {ex.Message}");
                }

                var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var regulationsRepository = scope.ServiceProvider.GetRequiredService<IRegulationsRepository>();
                // Ensure the roles exist
                var roles = RoleNames.All; // admin, subscriber, nonsubscriber, creator
                foreach (var role in roles)
                {
                    if (!roleManager.RoleExistsAsync(role).Result)
                    {
                        roleManager.CreateAsync(new IdentityRole(role)).Wait();
                    }
                }

                // Create the admin user (create-if-missing, no default password — see AdminSeeder).
                // Throws in Production when no admin exists and none can be created; that is the only
                // seeding failure allowed to stop the container besides the migration itself.
                var adminLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(AdminSeeder).FullName!);
                AdminSeeder
                    .SeedAsync(userManager, adminEmail, adminPassword, app.Environment.IsProduction(), adminLogger)
                    .GetAwaiter().GetResult();

                var currentRegulations = regulationsRepository.GetRegulations().Result;
                var currentPrivacyPolicy = regulationsRepository.GetPrivacyPolicy().Result;
                if (currentRegulations == null)
                {
                    regulationsRepository.UpdateRegulations(new DTOs.Regulations.WebsiteRegulationsDTO()
                    {
                        HtmlContent = RegulationsTemplate.For(app.Configuration)
                    }).Wait();
                }
                if(currentPrivacyPolicy == null)
                {
                    regulationsRepository.UpdatePrivacyPolicy(new DTOs.Regulations.WebsitePrivacyPolicyDTO()
                    {
                        HtmlContent = "<h3 class=\"ql-align-center\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">Polityka prywatności i plików cookies</span></h3><h3 class=\"ql-align-center\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">Serwisu …………. (dalej jako „Polityka”)</span></h3><p><br></p><h2><span style=\"background-color: transparent;\">1. Postanowienia ogólne</span></h2><p><br></p><ol><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Niniejsza Polityka określa zasady przetwarzania danych osobowych pozyskanych za&nbsp;pośrednictwem Serwisu internetowego („</span><strong style=\"background-color: transparent;\">Serwis</strong><span style=\"background-color: transparent;\">”) oraz w ramach świadczenia powiązanych z Serwisem Usług przez Administratora. Jeżeli z postanowień niniejszej Polityki nie wynika inaczej, terminy zdefiniowane i pisane z wielkiej litery w Regulaminie zamieszczonym pod adresem </span><span style=\"background-color: rgb(255, 255, 0);\">___</span><span style=\"background-color: transparent;\"> stosuje się również w niniejszej Polityce.&nbsp;&nbsp;</span></li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Administratorem danych osobowych w rozumieniu przepisów o ochronie danych osobowych jest&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;z siedzibą w (Kod pocztowy), ul…., wpisana do rejestru przedsiębiorców Krajowego Rejestru Sądowego prowadzonego przez Sąd Rejonowy ……, ….. Wydział Gospodarczy Krajowego Rejestru Sądowego pod numerem KRS ………., NIP ………………, REGON&nbsp;………………, kapitał zakładowy: ……………. PLN, (dalej jako „</span><strong style=\"background-color: transparent;\">Administrator</strong><span style=\"background-color: transparent;\">”).</span></li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Podstawą prawną przetwarzania danych osobowych przez Administratora jest:</span></li><li class=\"ql-align-justify\">Rozporządzenie Parlamentu Europejskiego i&nbsp;Rady (UE) 2016/679 z dnia 27 kwietnia 2016 r. w&nbsp;sprawie ochrony osób fizycznych w związku z&nbsp;przetwarzaniem danych osobowych i&nbsp;w&nbsp;sprawie swobodnego przepływu takich danych oraz uchylenia dyrektywy 95/46/WE - ogólne rozporządzenie o ochronie danych, (dalej jako „<strong>Rozporządzenie</strong>” lub „<strong>RODO</strong>”).&nbsp;</li><li class=\"ql-align-justify\">Ustawa z dnia 10 maja 2018 r. o ochronie danych osobowych Dz.U. 2019, poz. 1781, (dalej jako „<strong>Ustawa</strong>”).</li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Wszelki kontakt w zakresie ochrony danych osobowych należy kierować bezpośrednio do Administratora za pośrednictwem poczty elektronicznej na adres e-mail: </span><span style=\"background-color: rgb(255, 255, 0);\">___</span><span style=\"background-color: transparent;\">.</span></li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Administrator dokłada szczególnej staranności do poszanowania prywatności klientów Administratora (dalej jako „</span><strong style=\"background-color: transparent;\">Użytkownicy</strong><span style=\"background-color: transparent;\">”). Administrator gwarantuje poufność wszelkich przekazanych danych osobowych oraz zapewnia podjęcie wszelkich środków bezpieczeństwa i ochrony danych osobowych wymaganych przez przepisy o ochronie danych osobowych, w tym przepisy Rozporządzenia i Ustawy. Dane osobowe są gromadzone z należytą starannością i odpowiednio chronione przed dostępem do nich przez osoby do tego nieupoważnione.</span></li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Administrator nie podejmuje decyzji w indywidualnych przypadkach w sposób zautomatyzowany oraz&nbsp;nie stosuje profilowania Użytkowników. </span>Administrator nie gromadzi, ani nie przetwarza danych wrażliwych, zwanych w Rozporządzeniu „szczególnymi kategoriami danych osobowych”. W przypadku przesłania przez Użytkownika danych wrażliwych, Administrator nie będzie ich przetwarzał i natychmiast je usunie.&nbsp;</li></ol><p><br></p><h2><span style=\"background-color: transparent;\">2. Uprawnienia Użytkownika</span></h2><p><br></p><ol><li><strong style=\"background-color: transparent;\">Użytkownik Serwisu ma następujące prawa wynikające z przetwarzania jego danych osobowych:</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo żądania dostępu do własnych danych osobowych </strong><span style=\"background-color: transparent;\">– Użytkownik ma prawo do uzyskania potwierdzenia czy Administrator przetwarza jego dane osobowe, a jeżeli ma to miejsce, jest uprawniony do uzyskania dostępu do danych oraz otrzymania informacji dotyczących danych takich jak np.: cel przetwarzania, kategorie danych, informacje o odbiorcach lub kategoriach odbiorców, którym dane zostały lub zostaną ujawnione, planowany okres przechowywania danych osobowych bądź kryteria ustalania tego okresu; powyższe prawo obejmuje również prawo do otrzymania bezpłatnie kopii danych (za wszelkie kolejne kopie, o które zwróci się Użytkownik, Administrator może pobrać opłatę w rozsądnej wysokości wynikającej z kosztów administracyjnych),</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo do sprostowania danych osobowych</strong><span style=\"background-color: transparent;\">&nbsp;(gdy są one nieprawidłowe), co obejmuje także wniesienie żądania uzupełnienia niekompletnych danych osobowych,</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo do usunięcia danych osobowych</strong><span style=\"background-color: transparent;\">&nbsp;(tzw. „prawo do bycia zapomnianym”), w następujących okolicznościach: gdy dane osobowe Użytkownika nie są już niezbędne do celów, dla których zostały zebrane, Użytkownik cofnął zgodę na ich przetwarzanie i nie istnieje inna podstawa przetwarzania danych, Użytkownik wniósł sprzeciw wobec przetwarzania, dane osobowe były przetwarzane niezgodnie z prawem, dane osobowe muszą zostać usunięte w celu wywiązania się z obowiązku prawnego przewidzianego w Prawie Unii lub prawie państwa członkowskiego, któremu podlega Administrator, dane osobowe zostały zebrane w związku z oferowaniem usług społeczeństwa informacyjnego,</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo do ograniczenia przetwarzania danych</strong><span style=\"background-color: transparent;\">, gdy: Użytkownik kwestionuje prawidłowość danych osobowych (na okres pozwalający Administratorowi sprawdzenie prawidłowości tych danych), przetwarzanie jest niezgodne z prawem, a Użytkownik sprzeciwia się usunięciu danych, Administrator nie potrzebuje już danych osobowych do celów przetwarzania, ale są jednak potrzebne Użytkownikowi do ustalenia, dochodzenia lub obrony roszczeń, Użytkownik wniósł sprzeciw wobec przetwarzania do&nbsp;czasu stwierdzenia czy prawnie uzasadnione podstawy po stronie Administratora są nadrzędne wobec podstaw sprzeciwu Użytkownika,</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo do wniesienia sprzeciwu wobec przetwarzania</strong><span style=\"background-color: transparent;\">, gdy: Użytkownik nie chce, aby Administrator przetwarzał dane osobowe Użytkownika,&nbsp;</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo do przenoszenia danych</strong><span style=\"background-color: transparent;\">, w tym otrzymania od Administratora w ustrukturyzowanym, powszechnie używanym formacie nadającym się do odczytu maszynowego danych osobowych, które dostarczył Użytkownik, w tym prawo żądania by dane osobowe zostały przesłane przez Administratora bezpośrednio innemu Administratorowi (o ile jest to technicznie możliwe),</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo do cofnięcia wyrażanej zgody</strong><span style=\"background-color: transparent;\">&nbsp;na przetwarzanie danych w dowolnym momencie (przy czym cofnięcie zgody nie wpływa na zgodność z prawem przetwarzania, którego dokonano na podstawie wyrażonej zgody przed jej cofnięciem),</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">prawo wniesienia skargi do Prezesa Urzędu Ochrony Danych Osobowych</strong><span style=\"background-color: transparent;\">, gdy Użytkownik uzna, iż&nbsp;przetwarzanie danych osobowych narusza przepisy Rozporządzenia.</span></li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">W razie jakichkolwiek pytań związanych z przetwarzaniem danych osobowych oraz w celu realizacji powyższych uprawnień należy skontaktować się z Administratorem poprzez wiadomość e-mail.</span></li></ol><p><br></p><h2 class=\"ql-align-justify\"><span style=\"background-color: transparent;\">3. Odbiorcy danych</span></h2><p><br></p><ol><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Dla prawidłowego funkcjonowania Serwisu oraz profesjonalnego świadczenia swoich Usług, konieczne jest korzystanie przez Administratora z usług podmiotów zewnętrznych. Administrator korzysta wyłącznie z usług takich podmiotów, które zapewniają wystarczające gwarancje wdrożenia odpowiednich środków technicznych i organizacyjnych, tak by przetwarzanie spełniało wymogi Rozporządzenia i chroniło prawa osób, których dane dotyczą.&nbsp;</span></li><li class=\"ql-align-justify\"><span style=\"background-color: transparent;\">Administrator może korzystać w szczególności z następujących kategorii odbiorców:</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">dostawcy usług księgowych, prawnych i doradczych (w szczególności biuro księgowe, kancelaria prawna, firma windykacyjna)</strong><span style=\"background-color: transparent;\">,</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">dostawcy usług hostingowych,</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">dostawcy usług chmury obliczeniowej,</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">dostawcy systemu CRM,</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">dostawcy systemu do fakturowania,</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">dostawcy usług zaopatrujący Administratora w rozwiązania techniczne, informatyczne oraz organizacyjne (w szczególności dostawcy oprogramowania komputerowego do prowadzenia Serwisu i świadczenia usług, dostawcy poczty elektronicznej oraz dostawcy oprogramowania do zarządzania firmą i udzielania pomocy technicznej Administratorowi)</strong><span style=\"background-color: transparent;\">&nbsp;</span></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent;\">inne podmioty jeśli korzystanie z ich usług konieczne jest do prawidłowego działania Serwisu oraz świadczenia usług przez Administratora.</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Wszystkie podmioty, którym Administrator powierza przetwarzanie danych osobowych gwarantują stosowanie odpowiednich środków ochrony i bezpieczeństwa danych osobowych wymaganych przez przepisy prawa.</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Z każdym z podmiotów przetwarzających, stosownie do art. 28 ust. 3 Rozporządzenia, ma podpisaną umowę powierzenia przetwarzania danych osobowych.</strong></li><li class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Administrator może mieć obowiązek udzielania informacji zebranych przez Serwis upoważnionym organom na podstawie zgodnych z prawem żądań w zakresie wynikającym z żądania.</strong></li></ol><p class=\"ql-align-justify\"><br></p><h2 class=\"ql-align-justify\"><span style=\"background-color: transparent;\">4. Cele przetwarzania, okres przechowywania oraz zakres danych</span></h2><p><br></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent;\">1. Cel przetwarzania: </span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent;\">wykonanie Umowy Konta.</span></p><p><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Podstawa prawna: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">art.</span><span style=\"color: rgb(17, 17, 17);\"> 6 ust. 1 lit. b) Rozporządzenia.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Okres przechowywania: </strong><span style=\"color: rgb(17, 17, 17);\">okres niezbędny do wykonania, rozwiązania lub wygaśnięcia umowy.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Zakres danych: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">adres e-mail, </span><span style=\"color: rgb(17, 17, 17);\">imię i nazwisko lub nazwa Użytkownika.</span></p><p class=\"ql-align-justify\"><br></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent;\">2. Cel przetwarzania: </span></p><p class=\"ql-align-justify\">nawiązanie kontaktu z Administratorem poprzez wiadomość e-mail przez Użytkownika zalogowanego w Serwisie</p><p><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Podstawa prawna: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">art.</span><span style=\"color: rgb(17, 17, 17);\"> 6 ust. 1 lit. b) Rozporządzenia.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Okres przechowywania: </strong><span style=\"color: rgb(17, 17, 17);\">okres niezbędny do wykonania, rozwiązania lub wygaśnięcia umowy Konta.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Zakres danych: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">adres e-mail, </span><span style=\"color: rgb(17, 17, 17);\">imię i </span><span style=\"color: rgb(0, 0, 0); background-color: transparent;\">nazwisko lub nazwa Użytkownika.</span></p><p class=\"ql-align-justify\"><br></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">3.&nbsp;</span><span style=\"color: rgb(0, 0, 0);\">Cel przetwarzania: </span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">nawiązanie kontaktu z Administratorem poprzez wiadomość e-mail przez osobę niezalogowaną w Serwisie.</span><strong style=\"color: rgb(0, 0, 0);\">&nbsp;</strong></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Podstawa prawna: </strong><span style=\"color: rgb(17, 17, 17);\">art. 6 ust. 1 lit. a) Rozporządzenia.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Okres przechowywania: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">do momentu odwołania zgody przez Użytkownika, a&nbsp;po&nbsp;odwołaniu zgody przez okres odpowiadający okresowi przedawnienia roszczeń jakie może podnosić Administrator i jakie mogą być podnoszone wobec niego.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Zakres danych:</strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\"> imię, nazwisko, adres e-mail + dane dobrowolnie zamieszczone w treści wiadomości przez Użytkownika.</span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">Konsekwencją niepodania powyższych danych może być brak możliwości nawiązania kontaktu z Administratorem poprzez wiadomość e-mail.</span></p><p class=\"ql-align-justify\"><br></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">4. Cel przetwarzania: </span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">prowadzenie ksiąg rachunkowych</span><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">&nbsp;</strong></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Podstawa prawna: </strong><span style=\"color: rgb(17, 17, 17);\">art. 6 ust. 1 lit. c) Rozporządzenia w zw. z art. 86 § 1 ustawy z dnia 29 stycznia 1997 roku Ordynacja Podatkowa (tj. Dz.U. 2019, poz. 900) lub art. 74 ust. 2 ustawy z dnia 29 września 1994 r. o rachunkowości (tj. Dz.U. z 2019 r. poz. 351)</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Okres przechowywania: </strong><span style=\"color: rgb(17, 17, 17);\">Dane są przechowywane przez okres wymagany przepisami prawa nakazującymi Administratorowi&nbsp;przechowywanie ksiąg podatkowych (do czasu upływu okresu przedawnienia zobowiązania podatkowego, chyba że ustawy podatkowe stanowią inaczej) lub rachunkowych (5 lat, licząc od początku roku następującego po roku obrotowym, którego dane dotyczą).</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Zakres danych: </strong><span style=\"color: rgb(17, 17, 17);\">imię, nazwisko, adres siedziby.</span></p><p><br></p><p class=\"ql-align-justify\"><span style=\"color: rgb(17, 17, 17);\">5. Cel przetwarzania: </span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(17, 17, 17);\">ustalenie, dochodzenie lub obrona roszczeń jakie może podnosić Administrator lub jakie mogą być podnoszone wobec Administratora</span></p><p><strong style=\"color: rgb(17, 17, 17);\">Podstawa prawna: </strong><span style=\"color: rgb(17, 17, 17);\">art. 6 ust. 1 lit. f) Rozporządzenia.</span></p><p class=\"ql-align-justify\"><strong style=\"color: rgb(17, 17, 17);\">Okres przechowywania:</strong><span style=\"color: rgb(17, 17, 17);\"> Dane są przechowywane przez okres istnienia prawnie uzasadnionego interesu realizowanego przez Administratora, nie dłużej jednak niż przez okres przedawnienia roszczeń w stosunku do osoby, której dane dotyczą, z tytułu prowadzonej&nbsp;przez Administratora działalności gospodarczej. Okres przedawnienia określają przepisy prawa, w szczególności kodeksu cywilnego.&nbsp;</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(17, 17, 17);\">Zakres danych:</strong><span style=\"background-color: transparent; color: rgb(17, 17, 17);\"> imię, nazwisko, adres e-mail, adres zamieszkania.&nbsp;</span></p><p><br></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">6. Cel przetwarzania: </span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">prowadzenie marketingu usług własnych oraz zapewnienie jak najszerszej obecności w Internecie.</span></p><p><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Podstawa prawna:</strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\"> </span><span style=\"color: rgb(17, 17, 17);\">art. 6 ust. 1 lit. f) Rozporządzenia.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Okres przechowywania: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">Dane są przechowywane przez okres istnienia prawnie uzasadnionego interesu realizowanego przez Administratora, nie dłużej jednak niż przez okres przedawnienia roszczeń w stosunku do osoby, której dane dotyczą, z tytułu prowadzonej&nbsp;przez Administratora działalności gospodarczej. Okres przedawnienia określają przepisy prawa, w szczególności kodeksu cywilnego. </span><span style=\"color: rgb(17, 17, 17);\">Administrator nie może przetwarzać danych w celu marketingu bezpośredniego w przypadku wyrażenia skutecznego sprzeciwu w tym zakresie przez osobę, której dane dotyczą.</span></p><p class=\"ql-align-justify\"><strong style=\"background-color: transparent; color: rgb(0, 0, 0);\">Zakres danych: </strong><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">adres e-mail, imię i nazwisko lub nazwa Użytkownika.</span></p><p><br></p><h2><span style=\"color: rgb(0, 0, 0);\">5. Pliki cookies</span></h2><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">1. Serwis wykorzystuje pliki cookies, tj. </span><span style=\"color: rgb(0, 0, 0); background-color: transparent;\">niewielkie informacje tekstowe, przechowywane na urządzeniu końcowym Użytkownika (np. komputerze, smartfonie), które mogą być odczytywane przez system teleinformatyczny Administratora.</span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">2. Podczas pierwszej wizyty na stronie wyświetlana jest informacja na temat stosowania plików cookies wraz z pytaniem o zgodę na wykorzystywanie plików cookies. Użytkownik może zmienić ustawienia cookies z poziomu swojej przeglądarki albo w ogóle usunąć pliki cookies. Należy pamiętać, że wyłączenie plików cookies może powodować trudności w korzystaniu z Serwisu.</span><strong style=\"color: rgb(0, 0, 0);\">&nbsp;</strong></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">3. Administrator wykorzystuje pliki cookies własne w celu zapewnienia prawidłowego działania Serwisu.</span><span style=\"color: rgb(0, 0, 0); background-color: transparent;\">&nbsp;</span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">4. Serwis wykorzystuje funkcje zapewniane przez podmioty trzecie, co wiąże się z wykorzystywaniem plików cookies pochodzących od podmiotów trzecich.&nbsp;</span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">5. Pliki cookies są wykorzystywane w celu: identyfikacji Użytkowników; zapamiętywania aktywności użytkownika w Serwisie; zapamiętywania danych z wypełnianych formularzy lub danych logowania, prowadzenia statystyk.</span></p><p class=\"ql-align-justify\"><span style=\"color: rgb(0, 0, 0);\">6. Ustawienia przeglądarki internetowej w zakresie plików cookies są istotne z punktu widzenia zgody na korzystanie z plików cookies przez Serwis – zgodnie z przepisami taka zgoda może być również wyrażona poprzez ustawienia przeglądarki internetowej. W braku wyrażenia takiej zgody należy odpowiednio zmienić ustawienia przeglądarki internetowej w zakresie plików cookies.&nbsp;</span></p><p><br></p><h2><span style=\"color: rgb(0, 0, 0);\">6. Logi serwera</span></h2><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">1. Korzystanie z Serwisu wiąże się z przesyłaniem zapytań do serwera, na którym przechowywany jest Serwis. Każde zapytanie skierowane do serwera zapisywane jest w logach serwera.&nbsp;</span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">2. Logi obejmują m.in. adres IP Użytkownika, datę i czas serwera, informacje o przeglądarce internetowej i systemie operacyjnym Użytkownika. Logi zapisywane i przechowywane są na serwerze.&nbsp;</span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">3. Dane zapisane w logach serwera nie są kojarzone z konkretnymi osobami korzystającymi z Serwisu i&nbsp;nie są wykorzystywane przez Administratora w celu identyfikacji Użytkownika.</span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">4. Dane powyższe są wykorzystywane jedynie dla celów administrowania serwerem. Logi serwera stanowią wyłącznie materiał pomocniczy służący do administrowania stroną, a ich zawartość nie jest ujawniana nikomu poza osobami upoważnionymi do administrowania serwerem.&nbsp;</span></p><p><br></p><h2 class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">&nbsp;7. Postanowienia końcowe</span></h2><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">1. Niniejsza Polityka prywatności może ulec zmianie, o czym Administrator poinformuje Użytkownika z odpowiednim wyprzedzeniem.&nbsp;</span></p><p class=\"ql-align-justify\"><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">2. Niniejsza Polityka prywatności obowiązuje od dnia </span><span style=\"background-color: rgb(255, 255, 0); color: rgb(0, 0, 0);\">___</span><span style=\"background-color: transparent; color: rgb(0, 0, 0);\">.</span></p>"
                    }).Wait();
                }
                // Section Engine (L1): seed ONE published home page ("showcase") for the MyHub showcase
                // instance. Idempotent — keyed on the unique slug, so a redeploy never duplicates it and
                // never clobbers later edits. Per the resolved L1 deviations this is a NEW page at its own
                // slug (NOT root, NOT /about); the /about -> engine cutover is deferred to L3. The CTA is
                // Mode=BookCall -> a placeholder Calendly URL (renders as an external link until Calendly
                // ships), matching "one engine, both audiences" (showcase = BookCall).
                var seedMarketingPages = IsMarketingSeedEnabled(app.Configuration);
                if (seedMarketingPages && !db.Pages.Any(p => p.Slug == "showcase"))
                {
                    var showcaseSections = new List<Section>
                    {
                        new HeroSection
                        {
                            Heading = "Your videos. Your audience. Your revenue.",
                            Subheading = "MyHub is the creator-owned video platform: host, gate, and sell your films on your own branded site — subscriptions and one-off purchases, no middleman taking a cut of your audience.",
                            Cta = new Cta { Label = "Book a call", Mode = CtaMode.BookCall, Target = ShowcaseContentSeed.BookingUrlPlaceholder }
                        },
                        new RichTextSection
                        {
                            Heading = "Built for creators who want to own the relationship",
                            Body =
                                "Big platforms rent you an audience and keep the data, the payment relationship, and most of the money. MyHub flips that: your own domain, your own branding, your own subscribers — and payouts straight to your account.\n\n" +
                                "Upload once and MyHub handles adaptive streaming, secure token-gated playback, thumbnails, and even VR. Decide per film what's free, what's included in a subscription, and what's a paid unlock. No ads, no algorithm deciding who sees your work."
                        },
                        new CtaBannerSection
                        {
                            Heading = "See it running on your own catalogue",
                            Subheading = "A short call is the fastest way to see whether MyHub fits how you sell. Bring a film — we'll show you the whole flow.",
                            Cta = new Cta { Label = "Book a call", Mode = CtaMode.BookCall, Target = ShowcaseContentSeed.BookingUrlPlaceholder }
                        }
                    };

                    var now = DateTime.UtcNow;
                    db.Pages.Add(new Page
                    {
                        Slug = "showcase",
                        IsHome = true,
                        Title = "MyHub — the creator-owned video platform",
                        MetaDescription = "Host, gate, and sell your videos on your own branded site. Subscriptions and one-off purchases, payouts straight to you — no middleman.",
                        DraftDoc = showcaseSections,
                        PublishedDoc = showcaseSections,
                        UpdatedAt = now,
                        PublishedAt = now
                    });
                    db.SaveChanges();
                }

                // Data fix (idempotent): unmark any promo whose film is VR. A VR film can't inline-play in
                // the /about carousel (it needs the DeoVR handoff), so it must never be a promo — and a
                // VR promo used to 500 GET /About/promos when the URL was resolved by format. The mutator
                // now blocks VR at mark time; this retroactively clears any pre-existing bad row on boot.
                var aboutPromoRepository = scope.ServiceProvider.GetRequiredService<IAboutPromoRepository>();
                aboutPromoRepository.RemoveVrPromosAsync().GetAwaiter().GetResult();

                // One-time content seed of the /showcase marketing copy — via the existing SaveDraft+Publish
                // path (IPageService), guarded by a settings flag so it applies EXACTLY ONCE and never
                // clobbers later editor edits. Skipped under Testing (integration tests keep the original
                // seeded copy). Reuses the live BookCall CTA (mode+target — read, never invented) + the
                // VideoShowcase film ids, and points the Hero background at the hosted hero image. Wrapped so
                // a content-seed failure is NON-FATAL (never crashes boot).
                if (!app.Environment.IsEnvironment("Testing"))
                {
                    try
                    {
                        var settingsService = scope.ServiceProvider.GetRequiredService<ISettingsService>();
                        var settings = settingsService.Get();
                        if (seedMarketingPages && !settings.ShowcaseSeededV1)
                        {
                            var pageService = scope.ServiceProvider.GetRequiredService<IPageService>();
                            var current = pageService.GetPublishedBySlug("showcase").GetAwaiter().GetResult();
                            if (current != null)
                            {
                                var bookCall = FindBookCall(current.Sections);
                                var filmIds = current.Sections.OfType<VideoShowcaseSection>()
                                    .Select(v => v.FilmIds).FirstOrDefault() ?? new List<Guid>();
                                var clientBase = (app.Configuration["ClientUrl"] ?? string.Empty)
                                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .FirstOrDefault()?.TrimEnd('/') ?? string.Empty;
                                var doc = ShowcaseContentSeed.BuildSections(bookCall, filmIds, $"{clientBase}/hero-myhub-bg.png");

                                pageService.SaveDraft("showcase", doc).GetAwaiter().GetResult();
                                pageService.Publish("showcase").GetAwaiter().GetResult();
                                settings.ShowcaseSeededV1 = true;
                                settingsService.Update(settings).GetAwaiter().GetResult();
                                Console.WriteLine("[startup] /showcase content seed applied + published.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[startup] /showcase content seed skipped (non-fatal): {ex.Message}");
                    }

                    // L3f: migrate the SPA About page INTO the engine as its own page (slug "about") — same
                    // one-time guarded pattern (AboutSeededV1). Faithful reproduction (carousel + sales copy);
                    // NON-destructive (AboutComponent stays; only the /about URL moves once routing flips).
                    // Independent of the showcase seed above. Non-fatal on error.
                    try
                    {
                        var settingsService = scope.ServiceProvider.GetRequiredService<ISettingsService>();
                        var settings = settingsService.Get();
                        if (seedMarketingPages && !settings.AboutSeededV1)
                        {
                            var pageService = scope.ServiceProvider.GetRequiredService<IPageService>();
                            var promoFilmIds = aboutPromoRepository.ListPromoFilmsAsync().GetAwaiter().GetResult()
                                .Select(f => f.Id).ToList();
                            var doc = AboutContentSeed.BuildSections(promoFilmIds);

                            if (pageService.GetDraft("about").GetAwaiter().GetResult() == null)
                                pageService.CreatePage("about", AboutContentSeed.Title).GetAwaiter().GetResult();
                            pageService.SaveDraft("about", doc).GetAwaiter().GetResult();
                            pageService.UpdateMeta("about", new UpdatePageMetaRequest { Title = AboutContentSeed.Title, MetaDescription = AboutContentSeed.MetaDescription }).GetAwaiter().GetResult();
                            pageService.Publish("about").GetAwaiter().GetResult();
                            settings.AboutSeededV1 = true;
                            settings.AboutSeedVersion = AboutContentSeed.Version;
                            settingsService.Update(settings).GetAwaiter().GetResult();
                            Console.WriteLine("[startup] about engine page seeded + published.");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[startup] about seed skipped (non-fatal): {ex.Message}");
                    }

                    // COOLING-OFF seed: materialise the cooling-off defaults into the stored settings row
                    // so an operator can SEE the instance's mode/window instead of inferring it from an
                    // absent key. Behaviour does not depend on this — MyHubSettingsModel already defaults
                    // to None/14 when the key is missing — which is why the same one-time guard
                    // as the seeds above is enough: it writes once and never clobbers a later admin edit.
                    // Non-fatal, like its neighbours.
                    try
                    {
                        var settingsService = scope.ServiceProvider.GetRequiredService<ISettingsService>();
                        var settings = settingsService.Get();
                        if (!settings.CoolingOffSeededV1)
                        {
                            settings.CoolingOffSeededV1 = true;
                            settingsService.Update(settings).GetAwaiter().GetResult();
                            Console.WriteLine($"[startup] cooling-off settings seeded (mode {settings.CoolingOffMode}, {settings.CoolingOffDays} days).");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[startup] cooling-off settings seed skipped (non-fatal): {ex.Message}");
                    }

                    // INSTANCE seed (KAN-140): the per-instance branding + entry notice from the deploy's
                    // settings.seed.json (InstanceSeed:Path). Same ISettingsService write path as the seeds
                    // above, but versioned (InstanceSeedVersion) instead of a SeededV1 bool, and deliberately
                    // NOT wrapped in a catch: in Production a bad file must fail the container rather than
                    // bring the instance up on default branding. Unset path / absent file = no-op.
                    var instanceSeedLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(InstanceSettingsSeeder).FullName!);
                    InstanceSettingsSeeder.ApplyAsync(
                            scope.ServiceProvider.GetRequiredService<ISettingsService>(),
                            app.Configuration[InstanceSettingsSeeder.PathConfigKey],
                            app.Configuration["Storage:R2:PublicBaseUrl"],
                            app.Environment.IsProduction(),
                            instanceSeedLogger)
                        .GetAwaiter().GetResult();
                }
            }
            return app;
        }

        /// <summary>
        /// Where the <c>.changes/*.md</c> release notes live for THIS host.
        ///
        /// <para>
        /// Two candidates, because the content root and the assembly directory are the same place in the
        /// container and different places on a dev box. In the image, WORKDIR is /app and the publish
        /// output IS the content root, so <c>/app/.changes</c> resolves on the first candidate. Under
        /// <c>dotnet run</c> the content root is the PROJECT directory while the copied files land in
        /// bin/…/.changes, which is what the second candidate picks up — otherwise the seeder would be
        /// dead code in local development and only ever exercised in production.
        /// </para>
        /// <para>
        /// <c>Announcements:ChangesPath</c> overrides both (absolute, or relative to the content root) for
        /// an operator who mounts the notes from outside the image.
        /// </para>
        /// </summary>
        private static string ResolveChangesDirectory(WebApplication app)
        {
            var configured = app.Configuration["Announcements:ChangesPath"];
            if (!string.IsNullOrWhiteSpace(configured))
                return Path.IsPathRooted(configured)
                    ? configured
                    : Path.Combine(app.Environment.ContentRootPath, configured);

            var candidates = new[]
            {
                Path.Combine(app.Environment.ContentRootPath, AnnouncementSeeder.DefaultDirectoryName),
                Path.Combine(AppContext.BaseDirectory, AnnouncementSeeder.DefaultDirectoryName)
            };
            // Fall back to the FIRST candidate when neither exists, so the seeder's "nothing to seed" log
            // line names the path an operator would expect to fix.
            return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
        }

        // Reuse the EXACT live "Book a call" CTA (mode + target) already configured on the page — search
        // every section's CTA; never invent a URL. Fallback = the blank for the owner to fill in.
        private static Cta FindBookCall(IReadOnlyList<Section> sections)
        {
            foreach (var s in sections)
            {
                Cta? c = s switch
                {
                    HeroSection h => h.Cta,
                    CtaBannerSection b => b.Cta,
                    PricingSection p => p.Tiers.Select(t => t.Cta).FirstOrDefault(x => x != null && x.Mode == CtaMode.BookCall && !string.IsNullOrWhiteSpace(x.Target)),
                    _ => null,
                };
                if (c != null && c.Mode == CtaMode.BookCall && !string.IsNullOrWhiteSpace(c.Target)) return c;
            }
            return new Cta { Label = "Book a call", Mode = CtaMode.BookCall, Target = ShowcaseContentSeed.BookingUrlPlaceholder };
        }
    }
}
