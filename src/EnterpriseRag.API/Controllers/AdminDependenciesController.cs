using EnterpriseRag.API.Auth;
using EnterpriseRag.API.Health;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseRag.API.Controllers;

/// <summary>
/// Admin-only status of the AI dependencies (Ollama, Qdrant): the same cached probe the host-run API used to expose anonymously, but
/// reachable through the deployed proxy (only <c>/api/</c> is forwarded) and not open to the network. The body holds names, status
/// and a stable code, never details. The route answers 200 whatever the verdict (a 503 would read as "the API itself is down").
/// </summary>
[ApiController]
[Route("api/admin/dependencies")]
[Authorize(Policy = AuthenticationSetup.AdminOnlyPolicy)]
public sealed class AdminDependenciesController : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<DependencyHealthResponse>> Get([FromServices] DependencyHealthProbe probe, CancellationToken ct) =>
        Ok(DependencyHealthResponse.From(await probe.CheckAsync(ct)));
}
