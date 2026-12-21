// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.IO.Enumeration;
using System.Reflection;
using System.Text.Json;
using System.ClientModel;
using Microsoft.Extensions.Azure;
using ModelContextProtocol.Server;
using OpenAI;
using Microsoft.Copilot;
using Azure.Sdk.Tools.Cli.Commands;
using Azure.Sdk.Tools.Cli.CopilotAgents;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Helpers.Codeowners;
using Azure.Sdk.Tools.Cli.Helpers.EngSys;
using Azure.Sdk.Tools.Cli.Helpers.Pipeline;
using Azure.Sdk.Tools.Cli.Helpers.Codeowners.Rules;
using Azure.Sdk.Tools.Cli.Tools.Core;
using Azure.Sdk.Tools.Cli.Services.ApiReviewHub;
using Azure.Sdk.Tools.Cli.Services.APIView;
using Azure.Sdk.Tools.Cli.Services.Languages;
using Azure.Sdk.Tools.Cli.Services.Notification;
using Azure.Sdk.Tools.Cli.Services.SetupRequirements;
using Azure.Sdk.Tools.Cli.Services.TypeSpec;
using Azure.Sdk.Tools.Cli.Services.Upgrade;
using Azure.Sdk.Tools.Cli.Telemetry;
using Azure.Sdk.Tools.CodeownersUtils.Caches;
using Azure.Sdk.Tools.CodeownersUtils.Utils;

namespace Azure.Sdk.Tools.Cli.Services
{
    public static class ServiceRegistrations
    {
        /// <summary>
        /// This is the function that defines all of the services available to any tool instantiations
        /// </summary>
        /// <param name="services"></param>
        /// todo: make this use reflection to populate itself with all of our services and helpers
        public static void RegisterCommonServices(IServiceCollection services, OutputHelper.OutputModes outputMode)
        {
            // Services
            services.AddSingleton<IAzureService, AzureService>();
            services.AddSingleton<IDevOpsConnection, DevOpsConnection>();
            services.AddSingleton<IDevOpsService, DevOpsService>();
            services.AddSingleton<IGitHubService, GitHubService>();
            services.AddSingleton<IPackageApiMetadataService, PackageApiMetadataService>();
            services.AddSingleton<IServiceApiReadinessService, ServiceApiReadinessService>();
            services.AddSingleton<ReleasePlanReadinessService>();
            services.AddSingleton<IAzureSdkKnowledgeBaseService, AzureSdkKnowledgeBaseService>();
            services.AddSingleton<IUpgradeService, UpgradeService>();
            services.AddSingleton<INotificationService, NotificationService>();

            // APIView Services
            services.AddSingleton<IAPIViewAuthenticationService, APIViewAuthenticationService>();
            services.AddSingleton<IAPIViewHttpService, APIViewHttpService>();
            services.AddSingleton<IAPIViewReleaseStatusService, APIViewReleaseStatusService>();
            services.AddSingleton<IAPIViewService, APIViewService>();
            services.AddSingleton<IApiReviewHubService, ApiReviewHubService>();
            services.AddSingleton<IPackageReleaseStatusService, PackageReleaseStatusService>();

            services.AddScoped<LanguageService, DotNetLanguageService>();
            services.AddScoped<LanguageService, JavaLanguageService>();
            services.AddScoped<LanguageService, JavaScriptLanguageService>();
            services.AddScoped<LanguageService, PythonLanguageService>();
            services.AddScoped<LanguageService, GoLanguageService>();
            services.AddScoped<LanguageService, RustLanguageService>();

            // Helper classes
            services.AddSingleton<IFileHelper, FileHelper>();
            services.AddSingleton<IChangelogHelper, ChangelogHelper>();
            services.AddSingleton<ILogAnalysisHelper, LogAnalysisHelper>();
            services.AddSingleton<IGitHelper, GitHelper>();
            services.AddSingleton<ITestHelper, TrxTestHelper>();
            services.AddSingleton<ITestHelper, JUnitTestHelper>();
            services.AddSingleton<ITestResultParserResolver, TestResultParserResolver>();
            services.AddSingleton<ITypeSpecHelper, TypeSpecHelper>();
            services.AddSingleton<ISpecPullRequestHelper, SpecPullRequestHelper>();
            services.AddSingleton<IUserHelper, UserHelper>();
            services.AddSingleton<ICodeownersValidatorHelper, CodeownersValidatorHelper>();
            services.AddSingleton<ICodeownersGenerateHelper, CodeownersGenerateHelper>();
            services.AddSingleton<IPackageInfoHelper, PackageInfoHelper>();
            services.AddSingleton<RepoLabelCache>();
            services.AddSingleton<ITeamUserCache, TeamUserCache>();
            services.AddSingleton<UserOrgVisibilityCache>();
            services.AddSingleton<ICacheValidator, CacheValidator>();
            services.AddSingleton<ICodeownersManagementHelper, CodeownersManagementHelper>();
            services.AddSingleton<ICheckPackageHelper, CheckPackageHelper>();
            services.AddSingleton<ICodeownersAuditHelper, CodeownersAuditHelper>();

            services.AddSingleton<IAuditRule, InvalidOwnerRule>();
            services.AddSingleton<IAuditRule, MalformedTeamRule>();
            services.AddSingleton<IAuditRule, TeamNotWriteRule>();
            services.AddSingleton<IAuditRule, LabelNotInRepoLabelsRule>();
            services.AddSingleton<IAuditRule, ServiceAttentionMisuseRule>();
            services.AddSingleton<IAuditRule, LabelOwnerMissingOwnersRule>();
            services.AddSingleton<IAuditRule, LabelOwnerMissingLabelsRule>();
            services.AddSingleton<IEnvironmentHelper, EnvironmentHelper>();
            services.AddSingleton<IEnvFileHelper, EnvFileHelper>();
            services.AddSingleton<IMcpServerContextAccessor, McpServerContextAccessor>();
            if (outputMode == OutputHelper.OutputModes.Mcp)
            {
                services.AddSingleton<IRawOutputHelper, McpRawOutputHelper>();
            }
            else
            {
                services.AddSingleton<IRawOutputHelper>(_ => new OutputHelper(outputMode));
            }
            services.AddSingleton<ISpecGenSdkConfigHelper, SpecGenSdkConfigHelper>();
            services.AddSingleton<IInputSanitizer, InputSanitizer>();
            services.AddSingleton<ITspClientHelper, TspClientHelper>();
            services.AddSingleton<IAPIViewFeedbackService, APIViewFeedbackService>();
            services.AddScoped<IFeedbackClassifierService, FeedbackClassifierService>();
            services.AddScoped<ISdkBreakingChangeClassificationService, SdkBreakingChangeClassificationService>();
            services.AddScoped<IUserPromptProcessor, UserPromptProcessor>();

            // Process Helper Classes
            services.AddSingleton<INpxHelper, NpxHelper>();
            services.AddSingleton<INpmHelper, NpmHelper>();
            services.AddSingleton<IPowershellHelper, PowershellHelper>();
            services.AddSingleton<IProcessHelper, ProcessHelper>();
            services.AddSingleton<IMavenHelper, MavenHelper>();
            services.AddSingleton<IPythonHelper, PythonHelper>();
            services.AddSingleton<IGitCommandHelper, GitCommandHelper>();

            // Pipeline helpers
            services.AddSingleton<IPipelineIdentifierHelper, PipelineIdentifierHelper>();
            services.AddScoped<IPipelineAnalysisHelper, PipelineAnalysisHelper>();
            services.AddScoped<IGitHubWorkflowAnalysisHelper, GitHubWorkflowAnalysisHelper>();
            services.AddScoped<IPipelineFixEvaluatorHelper, PipelineFixEvaluatorHelper>();

            // Services that need to be scoped so we can track/update state across services per request
            services.AddScoped<TokenUsageHelper>();
            services.AddScoped<IOutputHelper>(_ => new OutputHelper(outputMode));
            services.AddScoped<ConversationLogger>();
            // Services depending on other scoped services
            services.AddScoped<ICommonValidationHelpers, CommonValidationHelpers>();
            services.AddScoped<IVerifySetupService, VerifySetupService>();

            // Copilot SDK services for new agents (CopilotAgent<T> pattern)
            // CopilotClient is a singleton because it manages the CLI process connection.
            // Each request creates its own CopilotSession via CreateSessionAsync(), which isolates conversation state.
            services.AddSingleton<CopilotClient>(sp =>
            {
                var logger = sp.GetService<ILogger<CopilotClient>>();
                return new CopilotClient(CreateCopilotClientOptions(logger));
            });
            services.AddSingleton<ICopilotClientWrapper, CopilotClientWrapper>();
            services.AddScoped<ICopilotAgentRunner, CopilotAgentRunner>();

            // TypeSpec Customization Service (uses Copilot SDK)
            services.AddScoped<ITypeSpecCustomizationService, TypeSpecCustomizationService>();


            services.AddHttpClient();
            services.AddHttpClient(ServiceApiReadinessService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddAzureClients(clientBuilder =>
            {
                // For more information about this pattern: https://learn.microsoft.com/en-us/dotnet/azure/sdk/dependency-injection
                var service = new AzureService();
                clientBuilder.UseCredential(service.GetCredential());
            });

            // Register OpenAI client with endpoint and authentication
            services.AddSingleton<OpenAIClient>(sp =>
            {
                var azureService = sp.GetRequiredService<IAzureService>();
                var credential = azureService.GetCredential();

                var openAiApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
                var openAiBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
                var azureOpenAiEndpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");

                Uri? endpoint = null;

                // Priority 1: Use OPENAI_BASE_URL if it exists
                if (!string.IsNullOrWhiteSpace(openAiBaseUrl))
                {
                    endpoint = new Uri(openAiBaseUrl);
                }

                // Priority 2: Use AZURE_OPENAI_ENDPOINT with /openai/v1 postfix if it exists
                else if (!string.IsNullOrWhiteSpace(azureOpenAiEndpoint))
                {
                    var baseEndpoint = azureOpenAiEndpoint.TrimEnd('/') + "/openai/v1";
                    endpoint = new Uri(baseEndpoint);
                }
                // Priority 3: If no OPENAI_API_KEY but no Azure endpoint, use openai-shared
                else if (string.IsNullOrWhiteSpace(openAiApiKey))
                {
                    endpoint = new Uri("https://openai-shared.openai.azure.com/openai/v1");
                }
                // Priority 4: OPENAI_API_KEY exists but no Azure endpoint - use standard OpenAI (no endpoint)

                // If we have an endpoint, use the Azure helper which handles bearer token vs API key
                if (endpoint != null)
                {
                    return AzureOpenAIClientHelper.CreateAzureOpenAIClient(endpoint, credential);
                }

                // For standard OpenAI (OPENAI_API_KEY exists, no Azure endpoint)
                return new OpenAIClient(new ApiKeyCredential(openAiApiKey!));
            });
        }

        /// <summary>
        /// Token resolution priority for Copilot SDK authentication:
        /// 1. AZSDK_COPILOT_GITHUB_TOKEN (explicit tool-specific override)
        /// 2. COPILOT_GITHUB_TOKEN (set by Copilot host in MCP mode)
        /// 3. GH_TOKEN (set by GitHub CLI, GitHub Actions, or login-to-github)
        /// 4. GITHUB_TOKEN (set by GitHub Actions or CI pipelines)
        /// This enables token inheritance from the MCP host so users running
        /// through VS Code Copilot or Copilot CLI agent don't need a separate copilot login.
        /// </summary>
        public static readonly string[] GitHubTokenEnvironmentVariables =
        [
            "AZSDK_COPILOT_GITHUB_TOKEN",
            "COPILOT_GITHUB_TOKEN",
            "GH_TOKEN",
            "GITHUB_TOKEN"
        ];

        public static CopilotClientOptions CreateCopilotClientOptions(ILogger<CopilotClient>? logger)
        {
            var cliPath = Environment.GetEnvironmentVariable("AZSDK_COPILOT_CLI_PATH");
            var githubToken = ResolveGitHubToken(logger);
            return new CopilotClientOptions
            {
                Mode = CopilotClientMode.CodingAgent,
                Runtime = RuntimeConnection.ForSpawnedStdio(
                    string.IsNullOrWhiteSpace(cliPath) ? null : cliPath.Trim()),
                GitHub = new ClientGitHubOptions { Token = githubToken },
                Observability = new ClientObservabilityOptions { Logger = logger }
            };
        }

        /// <summary>
        /// Resolves a GitHub token by checking environment variables in priority order.
        /// Returns the first non-empty token found, or null if none are set.
        /// </summary>
        public static string? ResolveGitHubToken(ILogger? logger = null)
        {
            foreach (var envVar in GitHubTokenEnvironmentVariables)
            {
                var token = Environment.GetEnvironmentVariable(envVar);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    logger?.LogDebug("Resolved GitHub token from {EnvironmentVariable}", envVar);
                    return token.Trim();
                }
            }

            logger?.LogDebug("No GitHub token found in environment variables");
            return null;
        }

        // Update checking and upgrade management in MCP server mode
        // requires sequencing events at specific points in the Host lifecycle
        // orchestrated via HostedServices
        public static void RegisterUpgradeServices(IServiceCollection services)
        {
            services
                .AddSingleton<UpgradeShutdownCoordinator>()
                .AddHostedService<UpgradeShutdownService>();

#if !DEBUG
            services.AddHostedService<UpgradeNotificationHostedService>();
#endif
        }

        // Once middleware support is added to the MCP SDK this should be replaced
        public static void RegisterInstrumentedMcpTools(IServiceCollection services, string[] args)
        {
            JsonSerializerOptions? serializerOptions = null;
            var toolTypes = SharedOptions.ToolsList;
            var toolMatchList = SharedOptions.GetToolsFromArgs(args);

            foreach (var toolType in toolTypes)
            {
                if (toolType is null)
                {
                    continue;
                }

                var toolMethods = toolType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                                    .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null);

                if (toolMatchList.Length > 0)
                {
                    toolMethods = toolMethods.Where(m =>
                    {
                        var attr = m.GetCustomAttribute<McpServerToolAttribute>();
                        return attr?.Name is not null && toolMatchList.Any(glob => FileSystemName.MatchesSimpleExpression(glob, attr.Name));
                    });
                }

                foreach (var toolMethod in toolMethods)
                {
                    services.AddSingleton((Func<IServiceProvider, McpServerTool>)(services =>
                    {
                        var options = new McpServerToolCreateOptions { Services = services, SerializerOptions = serializerOptions };
                        var innerTool = toolMethod.IsStatic
                            ? McpServerTool.Create(toolMethod, options: options)
                            : McpServerTool.Create(toolMethod, r => ActivatorUtilities.CreateInstance(r.Services, toolType), options);

                        var loggerFactory = services.GetRequiredService<ILoggerFactory>();
                        var logger = loggerFactory.CreateLogger(toolType);
                        var telemetryService = services.GetRequiredService<ITelemetryService>();
                        var mcpServerContextAccessor = services.GetRequiredService<IMcpServerContextAccessor>();
                        return new InstrumentedTool(telemetryService, logger, mcpServerContextAccessor, innerTool);
                    }));
                }
            }
        }
    }
}
