// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core;

public sealed partial class EditorDocument
{
    public void LinkNifProp(string interactionId, string field, string targetId)
    {
        var marker = RequireEditable(interactionId).Element ?? throw new InvalidOperationException("Select an NIF interaction.");
        var nif = marker.Properties.Interaction ?? throw new InvalidOperationException("Select an NIF interaction.");
        if (!NifCatalog.Get(nif.Type).Fields.Any(f => f.Key == field && f.Kind == "reference")) throw new InvalidDataException("Unknown NIF prop field.");
        var target = RequireEditable(targetId); var after = Project.Changes;
        if (target.Element is not null && target.Element.Properties.Kind is not (ElementKind.Entity or ElementKind.Door) || target.Element is null && target.Added is null)
            throw new InvalidOperationException("Link an authored mesh or entity, or paste an existing game NodeRef.");
        string reference = NodeReferences.Of(Project, targetId);
        if (reference.Length == 0)
        {
            reference = NodeReferences.Generated(Project.Id, targetId, target.Name);
            if (target.Added is { } mesh) after = after with { Added = after.Added.SetItem(targetId, mesh with { NodeReference = reference }) };
            else after = after with { Elements = after.Elements.SetItem(targetId, target.Element! with { NodeReference = reference }) };
        }
        var updated = nif.WithSetting(field, System.Text.Json.Nodes.JsonValue.Create(reference)) with { ObjectLinks = nif.ObjectLinks.SetItem(field, targetId) };
        after = after with { Elements = after.Elements.SetItem(interactionId, marker with { Properties = marker.Properties with { Interaction = updated } }) };
        NodeReferences.ValidateProject(Project with { Changes = after }); Execute("Link NIF prop", after);
    }

    public void SetNodeReference(string id, string reference)
    {
        reference = NodeReferences.Validate(reference.Trim());
        var item = RequireEditable(id);
        if (item.Element?.ReplacesNativePopulation == true) throw new InvalidOperationException("A native replacement keeps its original NodeRef. Duplicate it to create a new identity.");
        if (item.Element?.NodeReference == reference || item.Added?.NodeReference == reference) return;
        var after = Project.Changes;
        if (item.Element is { } element && element.Properties.Kind is not (ElementKind.NativeInteraction or ElementKind.CustomSound or ElementKind.Interior or ElementKind.Zone or ElementKind.PlantClearing))
            after = after with { Elements = after.Elements.SetItem(id, element with { NodeReference = reference }) };
        else if (item.Added is { } mesh)
            after = after with { Added = after.Added.SetItem(id, mesh with { NodeReference = reference }) };
        else throw new InvalidOperationException("NodeRefs can be assigned to project meshes and game-node elements. Existing game references are read-only.");
        NodeReferences.ValidateProject(Project with { Changes = after });
        Execute("Set NodeRef", after);
    }
}
