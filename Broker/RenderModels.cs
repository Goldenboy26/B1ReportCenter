using System;
using System.Collections.Generic;

namespace B1ReportSecurity.Broker
{
    // Phase B2 data shapes. No Crystal types here, so validation and the queue can be tested without Crystal.
    internal enum PValueType { Text, Number, Date, DateTime, Time, Boolean }
    internal enum PMode { Discrete, Range, DiscreteOrRange }

    internal sealed class ParamDef
    {
        public string Name, Label, SubReport, Default;     // SubReport null/empty = main report
        public PValueType Type; public PMode Mode; public bool Multi, Required;
    }

    // Values after validation: typed objects for Crystal plus canonical strings for the fingerprint.
    internal sealed class NormalizedParam
    {
        public ParamDef Def;
        public List<object> Discrete = new List<object>(); public List<string> DiscreteCanon = new List<string>();
        public List<object[]> Ranges = new List<object[]>(); public List<string[]> RangesCanon = new List<string[]>();
    }

    internal sealed class ValidationException : Exception
    {
        public readonly List<string> Errors;
        public ValidationException(List<string> errors) : base("Invalid parameters") { Errors = errors; }
    }

    internal sealed class ApiResult<T>
    {
        public int Status = 200; public string Error; public List<string> Errors; public T Value;
        public bool Ok { get { return Status == 200; } }
        public static ApiResult<T> Fail(int status, string error, List<string> errors = null) { return new ApiResult<T> { Status = status, Error = error, Errors = errors }; }
        public static ApiResult<T> Success(T v) { return new ApiResult<T> { Value = v }; }
    }

    internal sealed class RenderInfo { public string RenderId; public int PageCount; public bool Truncated, Locked, AlreadyPrinted; }
}
