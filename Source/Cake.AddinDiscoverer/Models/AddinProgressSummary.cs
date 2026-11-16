using Cake.AddinDiscoverer.Utilities;
using CsvHelper;
using System;

namespace Cake.AddinDiscoverer.Models
{
	[CsvRecord]
	internal partial class AddinProgressSummary
	{
		public string CakeVersion { get; set; }

		[CsvFormat(Constants.CSV_DATE_FORMAT)]
		public DateTime Date { get; set; }

		public int CompatibleCount { get; set; }

		public int TotalCount { get; set; }
	}
}
