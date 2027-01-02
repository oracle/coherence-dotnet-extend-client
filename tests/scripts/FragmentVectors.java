/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
import com.tangosol.io.ByteArrayWriteBuffer;
import com.tangosol.io.pof.ConfigurablePofContext;
import com.tangosol.util.ExternalizableHelper;
import com.tangosol.util.InvocableMap;
import com.tangosol.util.ValueExtractor;
import com.tangosol.util.extractor.ChainedFragmentExtractor;
import com.tangosol.util.extractor.FragmentExtractor;
import com.tangosol.util.extractor.IdentityExtractor;
import com.tangosol.util.extractor.UniversalExtractor;
import com.tangosol.util.filter.PresentFilter;
import com.tangosol.util.processor.CompositeProcessor;
import com.tangosol.util.processor.ConditionalProcessor;
import com.tangosol.util.processor.ExtractorProcessor;

import examples.Address;

import java.io.IOException;
import java.util.HexFormat;

/** Generate the independent Java POF vectors used by FragmentExtractorTests. */
class FragmentVectors
    {
    @SuppressWarnings("unchecked")
    public static void main(String[] args) throws IOException
        {
        if (args.length == 1 && "typed".equals(args[0]))
            {
            typed();
            return;
            }
        var projection = new FragmentExtractor<Address>(new ValueExtractor[] {
            new UniversalExtractor<>("getStreet()"),
            new UniversalExtractor<>("state"),
            new ChainedFragmentExtractor<Address, String>(
                new UniversalExtractor<>("getCity()"),
                new UniversalExtractor<>("substring()", new Object[] {1}),
                IdentityExtractor.INSTANCE,
                new UniversalExtractor<>("substring()", new Object[] {3}))});

        var result  = projection.extract(new Address("Main", "Boston", null, "02110"));
        var context = new ConfigurablePofContext("coherence-pof-config.xml");
        for (Object value : new Object[] {projection, result})
            {
            var buffer = new ByteArrayWriteBuffer(256);
            context.serialize(buffer.getBufferOutput(), value);
            System.out.println(HexFormat.of().formatHex(buffer.toByteArray()));
            }
        }

    @SuppressWarnings({"rawtypes", "unchecked"})
    private static void typed()
        {
        var projection = new FragmentExtractor<Address>(new ValueExtractor[] {
            new UniversalExtractor<>("city"), new UniversalExtractor<>("state")});
        var extract = new ExtractorProcessor(projection);
        var agent = new ConditionalProcessor(PresentFilter.INSTANCE,
            new CompositeProcessor(new InvocableMap.EntryProcessor[] {extract}));
        var fragment = projection.extract(new Address("Main", "Boston", null, "02110"));
        var context = new ConfigurablePofContext("coherence-pof-config.xml");
        for (Object value : new Object[] {agent, new Object[] {fragment}})
            {
            var binary = ExternalizableHelper.toBinary(value, context);
            System.out.println(HexFormat.of().formatHex(binary.toByteArray()));
            }
        }
    }
