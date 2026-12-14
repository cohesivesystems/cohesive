import Cohesive.Syntax.Entity

open Cohesive
open scoped Cohesive.Entity

def InventoryItem := entitySchema "example/inventory" 4 {
  sku : text, partition : text, available : integer
} identifiedBy sku partitionedBy partition
