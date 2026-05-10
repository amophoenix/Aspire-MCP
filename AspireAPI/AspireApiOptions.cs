using System;
using System.Collections.Generic;

namespace AspireAPI
{
    /// <summary>
    /// Configuration options for the AspireAPI service
    /// </summary>
    public class AspireApiOptions
    {
        /// <summary>
        /// Gets or sets the base URL for the Aspire Cloud API. Default is the
        /// production-write-guarded sandbox host so a fresh clone with no config
        /// cannot accidentally hit the production tenant. Override in
        /// appsettings.json (or AspireApi__BaseUrl env var) to point at production.
        /// </summary>
        public string BaseUrl { get; set; } = "https://cloudsandbox-api.youraspire.com";
        
        /// <summary>
        /// Gets or sets the API key for authenticating with the Aspire Cloud API
        /// </summary>
        public string ApiKey { get; set; }
        
        /// <summary>
        /// Gets or sets the client ID for authenticating with the OAuth server
        /// </summary>
        public string ClientId { get; set; }
        
        /// <summary>
        /// Gets or sets the client secret for authenticating with the OAuth server
        /// </summary>
        public string ClientSecret { get; set; }
        
        /// <summary>
        /// Gets or sets the OAuth server URL
        /// </summary>
        public string OAuthServerUrl { get; set; }

        /// <summary>
        /// Anthropic API key used by the SearchAspire composition tool to route
        /// natural-language queries onto the right List* endpoint. Optional;
        /// SearchAspire returns a helpful error when unset. ANTHROPIC_API_KEY
        /// in the environment overrides this.
        /// </summary>
        public string? AnthropicApiKey { get; set; }

        /// <summary>
        /// Optional override for the router model used by SearchAspire.
        /// Defaults to claude-haiku-4-5.
        /// </summary>
        public string? AnthropicRouterModel { get; set; }
        
        /// <summary>
        /// Gets or sets the authentication configuration
        /// </summary>
        public AuthConfig Auth { get; set; } = new AuthConfig();
        
        /// <summary>
        /// Gets or sets the timeout configuration
        /// </summary>
        public TimeoutConfig Timeouts { get; set; } = new TimeoutConfig();
        
        /// <summary>
        /// Gets or sets the retry configuration
        /// </summary>
        public RetryConfig Retries { get; set; } = new RetryConfig();
    }
    
    /// <summary>
    /// Configuration for request timeouts
    /// </summary>
    public class TimeoutConfig
    {
        /// <summary>
        /// Gets or sets the request timeout in seconds
        /// </summary>
        public int RequestTimeoutSeconds { get; set; } = 30;
        
        /// <summary>
        /// Gets or sets the connection timeout in seconds
        /// </summary>
        public int ConnectionTimeoutSeconds { get; set; } = 10;
    }
    
    /// <summary>
    /// Configuration for request retries
    /// </summary>
    public class RetryConfig
    {
        /// <summary>
        /// Gets or sets the maximum number of retries
        /// </summary>
        public int MaxRetries { get; set; } = 3;
        
        /// <summary>
        /// Gets or sets the delay between retries in seconds
        /// </summary>
        public int RetryDelaySeconds { get; set; } = 2;
    }
    
    /// <summary>
    /// Configuration for authentication
    /// </summary>
    public class AuthConfig
    {
        public bool UseTokenAuth { get; set; } = true;

        // Aspire's auth flow is `POST /Authorization {ClientId, Secret}` returning {Token, RefreshToken}.
        // ClientId/ClientSecret live on AspireApiOptions itself. Username/Password/CompanyKey are no longer used.

        public int RefreshTokenBeforeExpirationSeconds { get; set; } = 300;
    }
}