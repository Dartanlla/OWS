using OWSInventoryService;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);

InventoryApplication.Build(builder, isLambda: true).Run();
