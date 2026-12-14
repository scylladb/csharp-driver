//
//      Copyright (C) DataStax Inc.
//
//   Licensed under the Apache License, Version 2.0 (the "License");
//   you may not use this file except in compliance with the License.
//   You may obtain a copy of the License at
//
//      http://www.apache.org/licenses/LICENSE-2.0
//
//   Unless required by applicable law or agreed to in writing, software
//   distributed under the License is distributed on an "AS IS" BASIS,
//   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//   See the License for the specific language governing permissions and
//   limitations under the License.
//

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Cassandra.Requests;
using Cassandra.Responses;
using Cassandra.Serialization;
using Moq;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Cassandra.Tests
{
    [TestFixture]
    public class FrameParserTests
    {
        private const ProtocolVersion Version = ProtocolVersion.MaxSupported;
        private static readonly ISerializerManager Serializer = new SerializerManager(Version);
        private const int ReadFailureErrorCode = 0x1300;
        private const int WriteFailureErrorCode = 0x1500;

        [Test]
        public void Should_Parse_ErrorResponse_Of_Syntax_Error()
        {
            var body = GetErrorBody(0x2000, "Test syntax error");
            var header = FrameHeader.ParseResponseHeader(GetHeaderBuffer(body.Length), 0);
            var response = FrameParser.Parse(new Frame(header, new MemoryStream(body), Serializer.GetCurrentSerializer(), null, false));
            var ex = IsErrorResponse<SyntaxError>(response);
            Assert.AreEqual("Test syntax error", ex.Message);
        }

        [Test]
        public void Should_Parse_ErrorResponse_With_Warnings()
        {
            // Protocol warnings are [string list]: A [short] n, followed by n [string]
            var warningBuffers = BeConverter.GetBytes((ushort)1).Concat(GetProtocolString("Test warning"));
            var body = warningBuffers.Concat(GetErrorBody(0x2000, "Test syntax error")).ToArray();
            var header = FrameHeader.ParseResponseHeader(GetHeaderBuffer(body.Length, HeaderFlags.Warning), 0);
            var response = FrameParser.Parse(new Frame(header, new MemoryStream(body), Serializer.GetCurrentSerializer(), null, false));
            var ex = IsErrorResponse<SyntaxError>(response);
            Assert.AreEqual("Test syntax error", ex.Message);
        }

        [Test]
        public void Should_Parse_ErrorResponse_For_Read_Failure_Under_Protocol_V4()
        {
            // <cl><received><blockfor><numfailures><data_present>
            var additional = new byte[] { 0, (byte)ConsistencyLevel.LocalQuorum } // Consistency level
                            .Concat(new byte[] { 0, 0, 0, 1 }) // Received
                            .Concat(new byte[] { 0, 0, 0, 3 }) // Required
                            .Concat(new byte[] { 0, 0, 0, 2 }) // Failures (int)
                            .Concat(new byte[] { 1 }); // Data present
            var body = GetErrorBody(ReadFailureErrorCode, "Test error message", additional);
            var response = GetResponse(body, ProtocolVersion.V4);
            var ex = IsErrorResponse<ReadFailureException>(response);
            Assert.AreEqual(ConsistencyLevel.LocalQuorum, ex.ConsistencyLevel);
            Assert.AreEqual(1, ex.ReceivedAcknowledgements);
            Assert.AreEqual(3, ex.RequiredAcknowledgements);
            Assert.AreEqual(2, ex.Failures);
            Assert.True(ex.WasDataRetrieved);
            Assert.That(ex.Reasons, Is.Empty);
        }

        [Test]
        public void Should_Parse_ErrorResponse_For_Read_Failure_Under_Latest_Protocol()
        {
            // <cl><received><blockfor><reasons><data_present>
            var additional = new byte[] { 0, (byte)ConsistencyLevel.LocalQuorum } // Consistency level
                             .Concat(new byte[] { 0, 0, 0, 2 }) // Received
                             .Concat(new byte[] { 0, 0, 0, 3 }) // Required
                             .Concat(new byte[] { 0, 0, 0, 1 }) // Reasons length (int)
                             .Concat(new byte[] { 4, 10, 10, 0, 1 }) // Reasons first item IP
                             .Concat(new byte[] { 0, 5 }) // Reasons first item code
                             .Concat(new byte[] { 0 }); // Data present
            var body = GetErrorBody(ReadFailureErrorCode, "Test error message", additional);
            var response = GetResponse(body);
            var ex = IsErrorResponse<ReadFailureException>(response);
            Assert.AreEqual(ConsistencyLevel.LocalQuorum, ex.ConsistencyLevel);
            Assert.AreEqual(2, ex.ReceivedAcknowledgements);
            Assert.AreEqual(3, ex.RequiredAcknowledgements);
            Assert.AreEqual(1, ex.Failures);
            if (Version.SupportsFailureReasons())
            {
                Assert.False(ex.WasDataRetrieved);
                Assert.That(ex.Reasons, Is.EquivalentTo(new Dictionary<IPAddress, int>
                {
                    { IPAddress.Parse("10.10.0.1"), 5 }
                }));
            }
        }

        [Test]
        public void Should_Parse_ErrorResponse_For_Write_Failure_Under_Protocol_V4()
        {
            // <cl><received><blockfor><reasonmap><write_type>
            var additional = new byte[] { 0, (byte)ConsistencyLevel.All } // Consistency level
                             .Concat(new byte[] { 0, 0, 0, 1 }) // Received
                             .Concat(new byte[] { 0, 0, 0, 3 }) // Required
                             .Concat(new byte[] { 0, 0, 0, 2 }) // Failures (int)
                             .Concat(new byte[] { 0, (byte)"SIMPLE".Length }) // WriteType length
                             .Concat(Encoding.UTF8.GetBytes("SIMPLE")); // WriteType text

            var body = GetErrorBody(WriteFailureErrorCode, "Test error message", additional);
            var response = GetResponse(body, ProtocolVersion.V4);
            var ex = IsErrorResponse<WriteFailureException>(response);
            Assert.AreEqual(ConsistencyLevel.All, ex.ConsistencyLevel);
            Assert.AreEqual(1, ex.ReceivedAcknowledgements);
            Assert.AreEqual(3, ex.RequiredAcknowledgements);
            Assert.AreEqual(2, ex.Failures);
            Assert.AreEqual("SIMPLE", ex.WriteType);
            Assert.That(ex.Reasons, Is.Empty);
        }

        [Test]
        public void Should_Parse_ErrorResponse_For_Write_Failure_Under_Latest_Protocol()
        {
            // <cl><received><blockfor><numfailures><write_type>
            var additional = new byte[] { 0, (byte)ConsistencyLevel.Quorum } // Consistency level
                             .Concat(new byte[] { 0, 0, 0, 2 }) // Received
                             .Concat(new byte[] { 0, 0, 0, 3 }) // Required
                             .Concat(new byte[] { 0, 0, 0, 1 }) // Reasons length (int)
                             .Concat(new byte[] { 4, 12, 10, 0, 1 }) // Reasons first item IP
                             .Concat(new byte[] { 0, 4 }) // Reasons first item code
                             .Concat(new byte[] { 0, (byte)"COUNTER".Length }) // WriteType length
                             .Concat(Encoding.UTF8.GetBytes("COUNTER")); // WriteType text

            var body = GetErrorBody(WriteFailureErrorCode, "Test error message", additional);
            var response = GetResponse(body, ProtocolVersion.V5);
            var ex = IsErrorResponse<WriteFailureException>(response);
            Assert.AreEqual(ConsistencyLevel.Quorum, ex.ConsistencyLevel);
            Assert.AreEqual(2, ex.ReceivedAcknowledgements);
            Assert.AreEqual(3, ex.RequiredAcknowledgements);
            Assert.AreEqual(1, ex.Failures);
            if (Version.SupportsFailureReasons())
            {
                Assert.AreEqual("COUNTER", ex.WriteType);
                Assert.That(ex.Reasons, Is.EquivalentTo(new Dictionary<IPAddress, int>
                {
                    { IPAddress.Parse("12.10.0.1"), 4 }
                }));
            }
        }

        [TestCase(16)]
        [TestCase(1024)]
        public void Should_Return_Distinct_Byte_Arrays_For_Top_Level_Unmapped_Udt_Rows(int valueLength)
        {
            var row0Value = Enumerable.Repeat((byte)0x11, valueLength).ToArray();
            var row1Value = Enumerable.Repeat((byte)0x22, valueLength).ToArray();

            var body = new List<byte>();
            // Result kind: Rows (0x0002)
            body.AddRange(BeConverter.GetBytes(2));
            // Flags: GlobalTablesSpec (0x0001)
            body.AddRange(BeConverter.GetBytes(1));
            // Column count: 1
            body.AddRange(BeConverter.GetBytes(1));
            // Global table spec: keyspace, table
            body.AddRange(GetProtocolString("ks"));
            body.AddRange(GetProtocolString("tbl"));
            // Column 0: name + UDT type spec
            body.AddRange(GetProtocolString("u"));
            body.AddRange(BeConverter.GetBytes((ushort)ColumnTypeCode.Udt));
            body.AddRange(GetProtocolString("ks"));
            body.AddRange(GetProtocolString("my_udt"));
            body.AddRange(BeConverter.GetBytes((ushort)1)); // 1 field
            body.AddRange(GetProtocolString("f"));
            body.AddRange(BeConverter.GetBytes((ushort)ColumnTypeCode.Blob));
            // Row count: 2
            body.AddRange(BeConverter.GetBytes(2));
            // Row 0 value
            body.AddRange(BeConverter.GetBytes(row0Value.Length));
            body.AddRange(row0Value);
            // Row 1 value
            body.AddRange(BeConverter.GetBytes(row1Value.Length));
            body.AddRange(row1Value);

            var bodyBytes = body.ToArray();
            var headerBuffer = new byte[] { 0x80 | (int)ProtocolVersion.V4, 0, 0, 0, ResultResponse.OpCode }
                .Concat(BeConverter.GetBytes(bodyBytes.Length))
                .ToArray();
            var header = FrameHeader.ParseResponseHeader(headerBuffer, 0);
            var response = (ResultResponse)FrameParser.Parse(new Frame(
                header, new MemoryStream(bodyBytes), new SerializerManager(ProtocolVersion.V4).GetCurrentSerializer(), null, false));
            var rows = ((OutputRows)response.Output).RowSet.ToList();

            Assert.AreEqual(2, rows.Count);
            var actual0 = (byte[])rows[0][0];
            var actual1 = (byte[])rows[1][0];
            Assert.AreNotSame(actual0, actual1);
            CollectionAssert.AreEqual(row0Value, actual0);
            CollectionAssert.AreEqual(row1Value, actual1);
        }

        private static byte[] GetHeaderBuffer(int length, HeaderFlags flags = 0)
        {
            var headerBuffer = new byte[] { 0x80 | (int)Version, (byte)flags, 0, 0, ErrorResponse.OpCode }
                .Concat(BeConverter.GetBytes(length));
            return headerBuffer.ToArray();
        }

        private static byte[] GetErrorBody(int code, string message, IEnumerable<byte> additional = null)
        {
            // error body = [int][string][additional]
            return BeConverter.GetBytes(code)
                              .Concat(GetProtocolString(message))
                              .Concat(additional ?? new byte[0])
                              .ToArray();
        }

        private static Response GetResponse(byte[] body, ProtocolVersion version = Version)
        {
            var header = FrameHeader.ParseResponseHeader(GetHeaderBuffer(body.Length), 0);
            return FrameParser.Parse(new Frame(
                header, new MemoryStream(body), new SerializerManager(version).GetCurrentSerializer(), null, false));
        }

        private static byte[] GetProtocolString(string value)
        {
            var textBuffer = Encoding.UTF8.GetBytes(value);
            return BeConverter.GetBytes((ushort)textBuffer.Length).Concat(textBuffer).ToArray();
        }

        private static TException IsErrorResponse<TException>(Response response) where TException : DriverException
        {
            Assert.IsInstanceOf<ErrorResponse>(response);
            var ex = ((ErrorResponse)response).Output.CreateException();
            Assert.IsInstanceOf<TException>(ex);
            return (TException)ex;
        }
    }
}