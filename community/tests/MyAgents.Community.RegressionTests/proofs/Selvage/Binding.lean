import Selvage.Expr
import Selvage.Cil.Decode

/-!
# Theorem binding (LS-20, ADR-04)

`Contract.Obligation` is the required type of a contract rule over a method body read out of the
assembly. From checked contract data and the extracted bytes the pipeline generates a hull
theorem of exactly this type and has Lean check it. A proof of `True`, a theorem about a single
input, a stronger precondition or a different body fail the kernel's type check.

The obligation reads (section 17 of the implementation plan):

    The bytes decode to a method of the profile, every path of it is valid code, and for every
    admissible input x,
      precondition(x)  =>  there are enough steps and a result y
      such that the method successfully returns y and postcondition(x, y) holds.

A statement only for the case of a normal return would admit programs that always throw;
therefore the obligation demands the successful execution itself (`Selvage.Cil.Holds`).
-/

namespace Selvage

/-- The required type of a rule: the body decodes, every path of the decoded method is
    valid code, and the method is totally correct with respect to the contract, for all well-typed inputs. -/
def Contract.Obligation (contract : Contract) (body : List Nat) : Prop :=
  Cil.Obligation contract body

/-- The precondition is satisfiable: at least one well-typed input lies within the contract
    (LS-25). Without this evidence a rule with a contradictory precondition would be vacuously
    true. -/
def Contract.Satisfiable (contract : Contract) : Prop :=
  ∃ args : List Val, args.map Val.ty = contract.params ∧ Holds args none contract.requires

end Selvage
