// The sample's one plug-in, modelled for Mirage. No assembly runs: the data pack hands Mirage the function below for the
// type name of the plug-in. "node tools.mjs plugin" registers its step, and "reset" removes it.
import { plugin } from './model.mjs';

export const pluginTypes = {
  // After the title of a case changed: one change of another row, a comment, and one of the same row. The step filters on
  // the title, so its own change does not call it again.
  [plugin.typeName]: ({ context, service }) => {
    const id = context.PrimaryEntityId;
    const { smp_title: title } = service.retrieve('smp_case', id);
    service.create('smp_comment', { smp_name: 'Follow-up', smp_text: plugin.comment, smp_caseid: { id, logical_name: 'smp_case' } });
    service.update('smp_case', id, { smp_description: `${plugin.description} ${title}` });
  },
};
