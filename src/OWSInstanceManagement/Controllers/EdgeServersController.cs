using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OWSData.Repositories.Interfaces;
using OWSInstanceManagement.Services;
using OWSShared.Options;

namespace OWSInstanceManagement.Controllers
{
    [ApiController]
    [Route("api/Instance")]
    public class EdgeServersController : ControllerBase
    {
        private readonly IInstanceManagementRepository _repository;

        public EdgeServersController(IInstanceManagementRepository repository)
        {
            _repository = repository;
        }

        [HttpPost("ReconcileLauncher")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ReconcileLauncher([FromBody] OWSShared.RequestPayloads.ReconcileLauncherRequest request)
        {
            var (status, payload) = await LauncherCapacityOperation.Execute(
                System.Guid.TryParse(Request.Headers["X-CustomerGUID"], out var tenant) ? tenant : System.Guid.Empty,
                request, Request.Headers[ServerCredentials.LauncherHeader], _repository);
            return StatusCode(status, payload);
        }

        [HttpPost("AddEdgeServer")]
        [HttpPost("GetEdgeServer")]
        [HttpPost("GetEdgeServers")]
        [HttpPost("UpdateEdgeServer")]
        [HttpPost("DeleteEdgeServer")]
        [HttpPost("ProvisionEdgeServerCredential")]
        [HttpPost("SetEdgeServerReady")]
        [HttpPost("RevokeEdgeServerCredential")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ManageEdgeServer([FromBody] EdgeServerRequest request)
        {
            var path = Request.Path.Value.TrimEnd('/');
            if (!EdgeServerOperations.TryParseOperation(path[(path.LastIndexOf('/') + 1)..], out var operation))
                return NotFound();

            var (status, payload) = await EdgeServerOperations.ExecuteAsync(operation, request,
                Request.Headers[ServerCredentials.LauncherHeader], Request.Headers[ServerCredentials.CredentialHeader], _repository);
            return StatusCode(status, payload);
        }
    }
}
