/*
 * Copyright (c) 2000, 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

using Tangosol.IO.Pof;

namespace Tangosol.Util.Extractor
{
    /// <summary>
    /// Universal <see cref="IValueExtractor"/> implementation.
    /// </summary>
    /// <remarks>
    /// Local extraction accepts CLR property names, JavaBean accessors and
    /// methods ending in <c>()</c>. For example, <c>city</c> and <c>getCity()</c>
    /// can read a public <c>City</c> property. A missing dictionary key returns
    /// null. The original name and arguments are sent unchanged to Java.
    /// </remarks>
    /// <author>Cameron Purdy  2002.11.01</author>
    /// <author>Gene Gleyzer  2002.11.01</author>
    /// <author>Everett Williams  2007.02.01</author>
    /// <author>Joe Fialli  2017.11.20</author>
    /// <author>Patrick Fry  2024.09.13</author>
    /// <since>14.1.2.0.0</since>
    public class UniversalExtractor : AbstractExtractor, IValueExtractor, IPortableObject
    {
        #region Properties

        /// <summary>
        /// Get the method or property name.
        /// </summary>
        /// <value>
        /// the method or property name.
        /// </value>
        public virtual string Name
        {
            get { return m_name; }
        }

        /// <summary>
        /// Gets the array of arguments used to invoke the method.
        /// </summary>
        /// <value>
        /// The array of arguments used to invoke the method.
        /// </value>
        public virtual Object[] Parameters
        {
            get { return m_parameters; }
        }

        #endregion

        #region Constructors

        /// <summary>
        /// Default constructor (necessary for the IPortableObject interface).
        /// </summary>
        public UniversalExtractor()
        {}

        /// <summary>
        /// Construct a <b>UniversalExtractor</b> based on a member name.
        /// </summary>
        /// <param name="name">
        /// A method or property name.
        /// </param>
        public UniversalExtractor(string name)
            : this(name, null, VALUE)
        {
        }

        /// <summary>
        /// Construct a <b>UniversalExtractor</b>.
        /// </summary>
        /// <param name="name">
        /// A method or property name.
        /// </param>
        /// <param name="parameters">
        /// The array of arguments to be used in the method invocation;
        /// may be <c>null</c>.
        /// </param>
        public UniversalExtractor(string name, object[] parameters) 
            : this(name, parameters, VALUE)
        {
        }

        /// <summary>
        /// Construct a <b>UniversalExtractor</b> based on a method name,
        /// optional parameters and the entry extraction target.
        /// </summary>
        /// <param name="name">
        /// A method or property name.
        /// </param>
        /// <param name="parameters">
        /// The array of arguments to be used in the method invocation;
        /// may be <c>null</c>.
        /// </param>
        /// <param name="target">
        /// One of the <see cref="AbstractExtractor.VALUE"/> or
        /// <see cref="AbstractExtractor.KEY"/> values
        /// </param>
        public UniversalExtractor(string name, object[] parameters, int target)
        {
            Debug.Assert(name != null);

            if (parameters != null && parameters.Length > 0 && !name.EndsWith(METHOD_SUFFIX, StringComparison.Ordinal))
            {
                throw new ArgumentException("UniversalExtractor constructor: parameter name[value:" + name + "] must end with method suffix \"" + METHOD_SUFFIX + "\" when optional parameters provided");
            }
            m_name       = name;
            m_parameters = parameters;
            m_target     = target;
        }

        #endregion

        #region IValueExtractor implementation

        /// <summary>
        /// Read a public instance member, or return null for a null target.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// No accessible member matches the name and arguments unambiguously.
        /// </exception>
        public override object Extract(object target)
        {
            if (target == null)
            {
                return null;
            }

            var type = target.GetType();
            var reader = m_accessor;
            if (reader == null || reader.Type != type)
            {
                try
                {
                    reader = new Accessor(type, Resolve(type));
                }
                catch (AmbiguousMatchException e)
                {
                    throw new ArgumentException($"Ambiguous member '{m_name}' on {type.FullName}.", e);
                }

                // The same view may query multiple types concurrently. Publish the
                // type and reader together. Parameter values can change the overload.
                if (m_parameters is not { Length: > 0 })
                {
                    m_accessor = reader;
                }
            }
            return reader.Read(target);
        }

        /// <summary>Resolve a local accessor without rewriting the name sent to Java.</summary>
        private Func<object, object> Resolve(Type type)
        {
            if (string.IsNullOrEmpty(m_name) || m_name == METHOD_SUFFIX)
            {
                throw new InvalidOperationException("UniversalExtractor requires a member name.");
            }

            bool method = m_name.EndsWith(METHOD_SUFFIX, StringComparison.Ordinal);
            string name = method ? m_name[..^METHOD_SUFFIX.Length] : m_name;
            string property = PropertyName(name, method);
            if (property != null)
            {
                string pascal = Capitalize(property);
                var read = FindReader(type, property) ?? FindReader(type, pascal)
                    ?? FindReader(type, "get" + pascal) ?? FindReader(type, "Get" + pascal)
                    ?? FindReader(type, "is" + pascal) ?? FindReader(type, "Is" + pascal);
                if (read != null)
                {
                    return read;
                }
                if (typeof(IDictionary).IsAssignableFrom(type))
                {
                    return target => ((IDictionary) target)[property];
                }
            }
            else if (method)
            {
                var match = FindMethod(type, name) ?? FindMethod(type, Capitalize(name));
                if (match != null)
                {
                    return target => match.Invoke(target, m_parameters);
                }
            }
            throw new ArgumentException($"Missing or inaccessible member '{m_name}' on {type.FullName}.");
        }

        /// <summary>Java treats getX and isX as properties with or without parentheses.</summary>
        private string PropertyName(string name, bool method)
        {
            if (m_parameters is { Length: > 0 })
            {
                return null;
            }
            return BeanProperty(name) ?? (method ? null : name);
        }

        /// <summary>Canonical JavaBean property, shared with fragment key generation.</summary>
        internal static string BeanProperty(string name)
        {
            int prefix = name.StartsWith("get", StringComparison.Ordinal) ? 3 :
                         name.StartsWith("is", StringComparison.Ordinal) ? 2 : 0;
            return prefix > 0 && name.Length > prefix && char.IsUpper(name[prefix])
                ? char.ToLowerInvariant(name[prefix]) + name[(prefix + 1)..]
                : null;
        }

        /// <summary>Map a Java member name to its usual CLR spelling.</summary>
        private static string Capitalize(string name) => char.ToUpperInvariant(name[0]) + name[1..];

        /// <summary>Look up a public property, field or parameterless accessor.</summary>
        private Func<object, object> FindReader(Type type, string name)
        {
            var getter = type.GetProperty(name, PublicInstance, null, null, Type.EmptyTypes, null)?.GetGetMethod();
            if (getter != null)
            {
                return target => getter.Invoke(target, null);
            }
            var field = type.GetField(name, PublicInstance);
            if (field != null)
            {
                return field.GetValue;
            }
            var method = FindMethod(type, name);
            return method == null ? null : target => method.Invoke(target, null);
        }

        /// <summary>Resolve public instance methods, excluding setters and open generics.</summary>
        private MethodInfo FindMethod(Type type, string name)
        {
            object[] args = m_parameters ?? Array.Empty<object>();
            var candidates = type.GetMember(name, MemberTypes.Method, PublicInstance)
                .Cast<MethodInfo>()
                .Where(m => m.Name == name && !m.IsGenericMethod && !m.IsSpecialName && m.ReturnType != typeof(void))
                .Where(m => Matches(m.GetParameters(), args))
                .ToArray();
            if (candidates.Length < 2)
            {
                return candidates.FirstOrDefault();
            }
            return (MethodInfo) Type.DefaultBinder.BindToMethod(PublicInstance, candidates, ref args,
                null, null, null, out _);
        }

        /// <summary>
        /// Require assignable arguments. Reflection would otherwise convert a null
        /// reference to the default value of a non-nullable value parameter.
        /// </summary>
        private static bool Matches(ParameterInfo[] parameters, object[] arguments)
        {
            if (parameters.Length != arguments.Length)
            {
                return false;
            }
            for (int i = 0; i < parameters.Length; i++)
            {
                Type type = parameters[i].ParameterType;
                if (type.IsByRef || (arguments[i] == null
                    ? type.IsValueType && Nullable.GetUnderlyingType(type) == null
                    : !type.IsInstanceOfType(arguments[i])))
                {
                    return false;
                }
            }
            return true;
        }

        #endregion

        #region Object override methods

        /// <summary>
        /// Provide a human-readable description of this
        /// <see cref="IValueExtractor"/> object.
        /// </summary>
        /// <returns>
        /// A human-readable description of this <b>IValueExtractor</b>
        /// object.
        /// </returns>
        public override string ToString()
        {
            Object[] parameters = m_parameters;
            int      cParams    = parameters == null ? 0 : parameters.Length;

            StringBuilder sb = new StringBuilder();
            if (m_target == KEY)
            {
                sb.Append(".Key");
            }
            sb.Append('.').Append(m_name).Append('(');
            for (int i = 0; i < cParams; i++)
            {
                if (i != 0)
                {
                    sb.Append(", ");
                }
                sb.Append(parameters[i]);
            }
            sb.Append(')');

            return sb.ToString();
        }

        #endregion

        #region IPortableObject implementation

        /// <summary>
        /// Restore the contents of a user type instance by reading its state
        /// using the specified <see cref="IPofReader"/> object.
        /// </summary>
        /// <param name="reader">
        /// The <b>IPofReader</b> from which to read the object's state.
        /// </param>
        /// <exception cref="IOException">
        /// If an I/O error occurs.
        /// </exception>
        public virtual void ReadExternal(IPofReader reader)
        {
            m_accessor   = null;
            m_name       = reader.ReadString(0);
            m_parameters = (object[]) reader.ReadArray(1);
            m_target     = reader.ReadInt32(2);
        }

        /// <summary>
        /// Save the contents of a POF user type instance by writing its
        /// state using the specified <see cref="IPofWriter"/> object.
        /// </summary>
        /// <param name="writer">
        /// The <b>IPofWriter</b> to which to write the object's state.
        /// </param>
        /// <exception cref="IOException">
        /// If an I/O error occurs.
        /// </exception>
        public virtual void WriteExternal(IPofWriter writer)
        {
            string name = m_name;
            if (name == null)
            {
                throw new InvalidOperationException("UniversalExtractor was constructed without a method name");
            }
            writer.WriteString(0, name);
            writer.WriteArray(1, m_parameters);
            writer.WriteInt32(2, m_target);
        }

        #endregion

        #region Data members

        /// <summary>Only inspect the public instance API of the target.</summary>
        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;

        /// <summary>Keep the target type and reader together across concurrent calls.</summary>
        private sealed record Accessor(Type Type, Func<object, object> Read);

        /// <summary>Local reflection state is never part of the POF representation.</summary>
        [NonSerialized]
        private volatile Accessor m_accessor;

        /// <summary>
        /// The name of the member to invoke.
        /// </summary>
        protected string m_name;

        /// <summary>
        /// The parameter array.
        /// </summary>
        protected Object[] m_parameters;

        /// <summary>
        /// If m_name ends with this suffix, it represents a method name.
        /// </summary>
        public static readonly string METHOD_SUFFIX = "()";

        #endregion
    }
}
