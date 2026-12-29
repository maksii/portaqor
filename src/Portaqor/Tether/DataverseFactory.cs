using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>Makes the Dataverse members of a context.</summary>
internal sealed partial class DataverseFactory(DataverseTools tools, IDataverseConnection connection, ITableCatalog catalog, TimeProvider time, ILogger<DataverseFactory> logger) : IDataverseFactory
{
    public IDataverse CreateApplication(CallState call, string reason)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var originator = OriginatorText.Of(call);
            LogUse(logger, call.Name, originator, reason);
        }

        return new ApplicationDataverse(tools, call);
    }

    public IRecord CreateRecord(CallState call, CheckedRow row) => new CheckedRecord(connection, tools.Access, catalog, call, row);

    public IRecordList CreateList(CallState call) => new CheckedList(connection, tools.Access, time, call);

    public INewRecords CreateNewRecords(CallState call) => new CheckedNewRows(connection, tools.Access, tools.Chosen, call);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Work} for {Originator} uses Dataverse with all rights of the application: {Reason}")]
    private static partial void LogUse(ILogger logger, string work, string originator, string reason);
}
