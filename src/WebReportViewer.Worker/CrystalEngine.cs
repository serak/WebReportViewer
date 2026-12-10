using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using CrystalDecisions.CrystalReports.Engine;
using CrystalDecisions.Shared;

namespace WebReportViewer.Worker
{
    /// <summary>
    /// The only class that touches Crystal types. Keeping them out of every other class lets the
    /// worker start, and report a clear error, on machines where the runtime is missing.
    /// </summary>
    internal static class CrystalEngine
    {
        public static ReportInfoDto GetInfo(WorkerRequest request)
        {
            using (var doc = new ReportDocument())
            {
                try
                {
                    doc.Load(request.ReportPath, OpenReportMethod.OpenReportByTempCopy);

                    var info = new ReportInfoDto
                    {
                        Title = doc.SummaryInfo.ReportTitle,
                        Author = doc.SummaryInfo.ReportAuthor,
                        Subject = doc.SummaryInfo.ReportSubject,
                        Comments = doc.SummaryInfo.ReportComments,
                        HasSavedData = doc.HasSavedData,
                        Parameters = new List<ParameterInfoDto>(),
                    };

                    foreach (ParameterFieldDefinition definition in doc.DataDefinition.ParameterFields)
                    {
                        info.Parameters.Add(Describe(definition));
                    }

                    return info;
                }
                finally
                {
                    doc.Close();
                }
            }
        }

        public static void Export(WorkerRequest request)
        {
            ExportFormatType format = ParseFormat(request.Format);

            using (var doc = new ReportDocument())
            {
                try
                {
                    doc.Load(request.ReportPath, OpenReportMethod.OpenReportByTempCopy);

                    // Order matters: data sources and logon first, then refresh, then parameters.
                    // Changing the data source or refreshing discards parameter values already applied.
                    ApplyDataSources(doc, request.DataSources);
                    if (request.Connection != null)
                    {
                        ApplyConnection(doc, request.Connection);
                    }

                    if (request.Refresh)
                    {
                        doc.Refresh();
                    }

                    ApplyParameters(doc, request.Parameters);
                    doc.ExportToDisk(format, request.OutputPath);
                }
                finally
                {
                    doc.Close();
                }
            }
        }

        private static ExportFormatType ParseFormat(string format)
        {
            switch ((format ?? string.Empty).ToLowerInvariant())
            {
                case "pdf": return ExportFormatType.PortableDocFormat;
                case "xlsx": return ExportFormatType.ExcelWorkbook;
                case "xlsx-paged": return ExportFormatType.XLSXPagebased;
                case "xls": return ExportFormatType.Excel;
                case "xls-data": return ExportFormatType.ExcelRecord;
                case "doc": return ExportFormatType.WordForWindows;
                case "rtf": return ExportFormatType.RichText;
                case "rtf-editable": return ExportFormatType.EditableRTF;
                case "csv": return ExportFormatType.CharacterSeparatedValues;
                case "tsv": return ExportFormatType.TabSeperatedText;
                case "txt": return ExportFormatType.Text;
                case "xml": return ExportFormatType.Xml;
                case "rpt": return ExportFormatType.CrystalReport;
                default: throw new ArgumentException("Unsupported export format '" + format + "'.");
            }
        }

        private static void ApplyDataSources(ReportDocument doc, List<DataSourceDto> dataSources)
        {
            if (dataSources == null)
            {
                return;
            }

            foreach (DataSourceDto source in dataSources)
            {
                var data = new DataSet();
                data.ReadXml(source.Path, XmlReadMode.ReadSchema);

                if (string.IsNullOrEmpty(source.Subreport))
                {
                    doc.SetDataSource(data);
                }
                else
                {
                    doc.Subreports[source.Subreport].SetDataSource(data);
                }
            }
        }

        private static void ApplyConnection(ReportDocument doc, ConnectionDto connection)
        {
            ApplyConnection(doc.Database.Tables, connection);
            foreach (ReportDocument subreport in doc.Subreports)
            {
                ApplyConnection(subreport.Database.Tables, connection);
            }
        }

        private static void ApplyConnection(Tables tables, ConnectionDto connection)
        {
            foreach (Table table in tables)
            {
                TableLogOnInfo logOn = table.LogOnInfo;
                ConnectionInfo info = logOn.ConnectionInfo;

                if (connection.Server != null)
                {
                    info.ServerName = connection.Server;
                }

                if (connection.Database != null)
                {
                    info.DatabaseName = connection.Database;
                }

                if (connection.UserId != null)
                {
                    info.UserID = connection.UserId;
                }

                if (connection.Password != null)
                {
                    info.Password = connection.Password;
                }

                if (connection.IntegratedSecurity.HasValue)
                {
                    info.IntegratedSecurity = connection.IntegratedSecurity.Value;
                }

                table.ApplyLogOnInfo(logOn);
            }
        }

        private static void ApplyParameters(ReportDocument doc, Dictionary<string, object> parameters)
        {
            if (parameters == null || parameters.Count == 0)
            {
                return;
            }

            var lookup = new Dictionary<string, object>(parameters, StringComparer.OrdinalIgnoreCase);

            foreach (ParameterFieldDefinition definition in doc.DataDefinition.ParameterFields)
            {
                // Linked subreport parameters receive their value from the main report.
                if (definition.IsLinked())
                {
                    continue;
                }

                object json;
                if (!TryFindValue(lookup, definition, out json))
                {
                    continue;
                }

                var values = new ParameterValues();
                if (json == null)
                {
                    if (!definition.EnableNullValue)
                    {
                        continue;
                    }

                    values.Add(new ParameterDiscreteValue { Value = null });
                }
                else
                {
                    ValueKind kind = ToValueKind(definition.ParameterValueKind);
                    foreach (object item in ParameterConverter.AsList(json))
                    {
                        values.Add(ToParameterValue(item, kind, definition.Name));
                    }
                }

                definition.ApplyCurrentValues(values);
            }
        }

        private static bool TryFindValue(Dictionary<string, object> lookup, ParameterFieldDefinition definition, out object json)
        {
            if (string.IsNullOrEmpty(definition.ReportName))
            {
                return lookup.TryGetValue(definition.Name, out json);
            }

            // A subreport parameter takes "name@subreport" if present, else the plain name.
            return lookup.TryGetValue(definition.Name + "@" + definition.ReportName, out json) ||
                   lookup.TryGetValue(definition.Name, out json);
        }

        private static ParameterValue ToParameterValue(object json, ValueKind kind, string name)
        {
            object from, to;
            bool includeFrom, includeTo;
            if (ParameterConverter.TryGetRange(json, out from, out to, out includeFrom, out includeTo))
            {
                return new ParameterRangeValue
                {
                    StartValue = ParameterConverter.ToEngineValue(from, kind, name),
                    EndValue = ParameterConverter.ToEngineValue(to, kind, name),
                    LowerBoundType = from == null ? RangeBoundType.NoBound : includeFrom ? RangeBoundType.BoundInclusive : RangeBoundType.BoundExclusive,
                    UpperBoundType = to == null ? RangeBoundType.NoBound : includeTo ? RangeBoundType.BoundInclusive : RangeBoundType.BoundExclusive,
                };
            }

            return new ParameterDiscreteValue { Value = ParameterConverter.ToEngineValue(json, kind, name) };
        }

        private static ParameterInfoDto Describe(ParameterFieldDefinition definition)
        {
            ValueKind kind = ToValueKind(definition.ParameterValueKind);
            bool isSubreport = !string.IsNullOrEmpty(definition.ReportName);
            ParameterFieldUsage2 usage = definition.ParameterFieldUsage2;

            return new ParameterInfoDto
            {
                Key = isSubreport ? definition.Name + "@" + definition.ReportName : definition.Name,
                Name = definition.Name,
                Subreport = isSubreport ? definition.ReportName : null,
                Prompt = definition.PromptText,
                Type = ParameterConverter.TypeName(kind),
                Source = ToSource(definition.ParameterType),
                AllowDiscrete = definition.DiscreteOrRangeKind != DiscreteOrRangeKind.RangeValue,
                AllowRange = definition.DiscreteOrRangeKind != DiscreteOrRangeKind.DiscreteValue,
                Multiple = definition.EnableAllowMultipleValue,
                Optional = definition.IsOptionalPrompt,
                Nullable = definition.EnableNullValue,
                AllowCustomValues = definition.EnableAllowEditingDefaultValue,
                InUse = (usage & ParameterFieldUsage2.NotInUse) == 0,
                Linked = definition.IsLinked(),
                HasCurrentValue = definition.HasCurrentValue,
                EditMask = definition.EditMask,
                Minimum = ParameterConverter.ToJsonValue(definition.MinimumValue, kind),
                Maximum = ParameterConverter.ToJsonValue(definition.MaximumValue, kind),
                DefaultValues = Describe(definition.DefaultValues, kind),
                CurrentValues = Describe(definition.CurrentValues, kind),
            };
        }

        private static List<ParameterValueDto> Describe(ParameterValues values, ValueKind kind)
        {
            var result = new List<ParameterValueDto>();
            if (values == null)
            {
                return result;
            }

            foreach (ParameterValue value in values)
            {
                var discrete = value as ParameterDiscreteValue;
                if (discrete != null)
                {
                    result.Add(new ParameterValueDto
                    {
                        Value = ParameterConverter.ToJsonValue(discrete.Value, kind),
                        Description = discrete.Description,
                    });
                    continue;
                }

                var range = value as ParameterRangeValue;
                if (range != null)
                {
                    result.Add(new ParameterValueDto
                    {
                        IsRange = true,
                        Description = range.Description,
                        From = range.LowerBoundType == RangeBoundType.NoBound ? null : ParameterConverter.ToJsonValue(range.StartValue, kind),
                        To = range.UpperBoundType == RangeBoundType.NoBound ? null : ParameterConverter.ToJsonValue(range.EndValue, kind),
                        IncludeFrom = range.LowerBoundType != RangeBoundType.BoundExclusive,
                        IncludeTo = range.UpperBoundType != RangeBoundType.BoundExclusive,
                    });
                }
            }

            return result;
        }

        private static ValueKind ToValueKind(ParameterValueKind kind)
        {
            switch (kind)
            {
                case ParameterValueKind.NumberParameter: return ValueKind.Number;
                case ParameterValueKind.CurrencyParameter: return ValueKind.Currency;
                case ParameterValueKind.BooleanParameter: return ValueKind.Boolean;
                case ParameterValueKind.DateParameter: return ValueKind.Date;
                case ParameterValueKind.DateTimeParameter: return ValueKind.DateTime;
                case ParameterValueKind.TimeParameter: return ValueKind.Time;
                default: return ValueKind.String;
            }
        }

        private static string ToSource(ParameterType type)
        {
            switch (type)
            {
                case ParameterType.StoreProcedureParameter: return "storedProcedure";
                case ParameterType.QueryParameter: return "query";
                case ParameterType.ConnectionParameter: return "connection";
                case ParameterType.MetaDataParameter: return "metadata";
                default: return "report";
            }
        }
    }
}
