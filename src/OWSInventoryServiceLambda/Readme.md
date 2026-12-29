# OWSInventoryServiceLambda

Deploy this ZIP to run the OWS inventory HTTP API behind API Gateway. The wrapper uses the same inventory routes, authorization, and PostgreSQL receipt checks as the standalone service. Run the inventory sync worker as a separate, always-running process connected to the same PostgreSQL database and Redis instance. The Lambda wrapper leaves the worker disabled.

## Build the upload ZIP

Run these commands from the repository root with the .NET 10 SDK and Amazon.Lambda.Tools.

~~~powershell
# Install once if the Lambda tooling is missing.
dotnet tool install --global Amazon.Lambda.Tools

$zip = Join-Path (Get-Location) 'artifacts/OWSInventoryServiceLambda.zip'
dotnet lambda package --project-location src/OWSInventoryServiceLambda --output-package $zip --disable-interactive true
~~~

Use the resulting artifacts/OWSInventoryServiceLambda.zip directly. The archive contains the executable assembly and its dependencies at the root.

## Deploy in the AWS console

1. Apply the [inventory migration](../.docker/postgres/z-inventory.sql) to your OWS PostgreSQL database if the inventory schema is missing, and again before each upgrade of the worker or this Lambda. Start the inventory sync worker with Inventory__RunWorker=true and give it the same PostgreSQL and Redis endpoints as the Lambda. [Inventory configuration and worker setup](../../docs/api/owsinventoryservice.md#start-the-service)
2. In Lambda, create an Event Function named OWSInventoryServiceLambda. Choose the managed .NET 10 runtime (dotnet10), x86_64 architecture, and ZIP packaging. In Runtime settings, enter `OWSInventoryServiceLambda` as the handler. This wrapper starts through the top-level statements in Program.cs, so Lambda uses the executable assembly name. Class library handlers use the `Assembly::Namespace.Class::Method` format. Start with 512 MB of memory and a 15-second timeout. In the Code tab, upload the ZIP. [Lambda runtimes](https://docs.aws.amazon.com/lambda/latest/dg/lambda-runtimes.html) · [Executable assembly handlers](https://docs.aws.amazon.com/lambda/latest/dg/csharp-handler.html#csharp-handler-executable)
3. Give the function an execution role that can write CloudWatch logs. If PostgreSQL or Redis is private, attach the Lambda to subnets that can reach both endpoints, give the role VPC network-interface permissions, and allow the Lambda security group to reach the database and cache ports. [Lambda VPC setup and permissions](https://docs.aws.amazon.com/lambda/latest/dg/configuration-vpc.html)
4. In the function's environment variables, set the connection values and configure one credential entry per trusted caller. Increment the credential index for each additional entry.

   | Variable | Value |
   | --- | --- |
   | ConnectionStrings__InventoryPostgres | Npgsql connection string for the OWS PostgreSQL database. |
   | ConnectionStrings__InventoryRedis | StackExchange.Redis connection string for the inventory cache. |
   | Inventory__Credentials__0__Name | Trusted service identity used in inventory authority checks. |
   | Inventory__Credentials__0__CustomerGuid | That service identity's OWS customer UUID. |
   | Inventory__Credentials__0__Sha256 | The hex SHA-256 digest of the caller's bearer token. |
   | Inventory__Credentials__0__Manage | Set to true for an authorized inventory management identity. |

   If you override Inventory__RetrySeconds, use the same value on the Lambda and worker. Set a small PostgreSQL Maximum Pool Size for each Lambda execution environment and choose reserved concurrency to fit the database connection budget alongside OWS and the worker. [Inventory authentication](../../docs/api/owsinventoryservice.md#api) · [Lambda reserved concurrency](https://docs.aws.amazon.com/lambda/latest/dg/configuration-concurrency.html)
5. In API Gateway, create an **HTTP API** with a Lambda proxy integration targeting the function. Select payload format **2.0**, a **$default** route, and a **$default** stage. When creating the integration in the console, allow API Gateway to invoke the function. Keep the endpoint for trusted services and have callers send the existing Authorization bearer header. Attaching Lambda to a VPC controls access to PostgreSQL and Redis. The HTTP API still has an internet-addressable endpoint. [API Gateway HTTP API integration](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-develop-integrations-lambda.html)

## Verify after deployment

Use the HTTP API invoke URL as the base. GET /health/live should return 200 when the wrapper starts. GET /health/ready should return 200 when Lambda can reach PostgreSQL with the inventory migration installed and ping Redis. Then use a trusted bearer token to submit a test inventory command for a character you control. If the API returns 202, follow the Location header until the command returns its committed receipt. This exercises the sync worker as well as the Lambda API. [Command and receipt contract](../../docs/api/owsinventoryservice.md#api)

