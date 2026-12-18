//
//      Copyright (C) ScyllaDB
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
using Cassandra.Connections;
using NUnit.Framework;

namespace Cassandra.Tests.Connections
{
    /// <summary>
    /// <see cref="LwtInfo"/> reads the <c>SCYLLA_LWT_ADD_METADATA_MARK</c> extension from <c>SUPPORTED</c>. Its
    /// mask decides which prepared statements count as LWT, and that changes how they are routed.
    /// </summary>
    [TestFixture]
    public class LwtInfoTests
    {
        private const string Key = "SCYLLA_LWT_ADD_METADATA_MARK";
        private const string MaskPrefix = "LWT_OPTIMIZATION_META_BIT_MASK=";

        [Test]
        public void Should_ReturnNull_When_TheExtensionIsNotAdvertised()
        {
            Assert.That(LwtInfo.ParseLwtInfo(new Dictionary<string, string[]>()), Is.Null);
        }

        [Test]
        public void Should_ReturnNull_When_TheExtensionHasNoValueList()
        {
            Assert.That(LwtInfo.ParseLwtInfo(new Dictionary<string, string[]> { { Key, null } }), Is.Null);
        }

        [Test]
        public void Should_ReturnNull_When_TheExtensionDoesNotHaveExactlyOneValue()
        {
            Assert.That(LwtInfoTests.Parse(), Is.Null);
            Assert.That(LwtInfoTests.Parse(MaskPrefix + "1", MaskPrefix + "2"), Is.Null);
        }

        [Test]
        public void Should_ReturnNull_When_TheValueIsNull()
        {
            Assert.That(LwtInfoTests.Parse(new string[] { null }), Is.Null);
        }

        [Test]
        [TestCase("", TestName = "an empty value")]
        [TestCase("LWT_OPTIMIZATION_META_BIT_MASK", TestName = "the parameter name without '='")]
        [TestCase("lwt_optimization_meta_bit_mask=1", TestName = "the parameter name in another case")]
        [TestCase("OTHER_PARAMETER=1", TestName = "another parameter")]
        public void Should_ReturnNull_When_TheValueIsNotTheMaskParameter(string value)
        {
            Assert.That(LwtInfoTests.Parse(value), Is.Null);
        }

        [Test]
        [TestCase("", TestName = "no number")]
        [TestCase("abc", TestName = "not a number")]
        [TestCase("99999999999999999999", TestName = "a number beyond the range of a long")]
        public void Should_ReturnNull_When_TheMaskIsNotANumber(string mask)
        {
            Assert.That(LwtInfoTests.Parse(MaskPrefix + mask), Is.Null);
        }

        /// <summary>
        /// The server sends the mask as an unsigned 32-bit integer, so a mask on the sign bit arrives as a
        /// number no <c>int</c> can hold. ScyllaDB sends exactly that: <c>2147483648</c>, bit 31.
        /// </summary>
        [Test]
        [TestCase("1", 1)]
        [TestCase("2147483647", int.MaxValue, TestName = "the largest mask that needs no folding")]
        [TestCase("2147483648", int.MinValue, TestName = "the mask ScyllaDB sends folds onto the sign bit")]
        [TestCase("4294967295", -1, TestName = "the largest unsigned 32-bit mask folds to all bits set")]
        public void Should_ReadTheMaskAsAnUnsigned32BitInteger(string mask, int expected)
        {
            Assert.That(LwtInfoTests.Parse(MaskPrefix + mask).GetMask(), Is.EqualTo(expected));
        }

        /// <summary>
        /// The mask ScyllaDB sends is the sign bit, so a check that compares the masked flags with zero
        /// (<c>&gt; 0</c>) would never see an LWT statement.
        /// </summary>
        [Test]
        public void IsLwt_Should_RecogniseTheSignBitMask()
        {
            var lwtInfo = LwtInfoTests.Parse(MaskPrefix + "2147483648");

            Assert.That(lwtInfo.IsLwt(int.MinValue), Is.True);
            Assert.That(lwtInfo.IsLwt(int.MinValue | 0x0001), Is.True, "other flags set as well");
            Assert.That(lwtInfo.IsLwt(0x0001), Is.False);
            Assert.That(lwtInfo.IsLwt(0), Is.False);
        }

        /// <summary>
        /// A single-bit mask cannot tell "every masked bit is set" from "some masked bit is set"; a mask of
        /// two bits can.
        /// </summary>
        [Test]
        public void IsLwt_Should_RequireEveryBitOfTheMask()
        {
            var lwtInfo = LwtInfoTests.Parse(MaskPrefix + "6");

            Assert.That(lwtInfo.IsLwt(0b0110), Is.True);
            Assert.That(lwtInfo.IsLwt(0b0111), Is.True, "a flag outside the mask set as well");
            Assert.That(lwtInfo.IsLwt(0b0010), Is.False, "only one of the two masked bits");
            Assert.That(lwtInfo.IsLwt(0b0100), Is.False, "only the other masked bit");
            Assert.That(lwtInfo.IsLwt(0b0001), Is.False);
        }

        private static LwtInfo Parse(params string[] values)
        {
            return LwtInfo.ParseLwtInfo(new Dictionary<string, string[]> { { Key, values } });
        }
    }
}
